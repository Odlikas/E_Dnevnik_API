using System.Net;
using System.Threading.RateLimiting;
using E_Dnevnik_API.Database;
using E_Dnevnik_API.ScrapingServices;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Stripe;

var builder = WebApplication.CreateBuilder(args);

// sluša na heroku portu ili lokalno na 5168
var port = Environment.GetEnvironmentVariable("PORT") ?? "5168";
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Any, int.Parse(port));
});

// registracija svih servisa za scraping
builder.Services.AddScoped<ScraperService>();
builder.Services.AddScoped<SpecificSubjectScraperService>();
builder.Services.AddScoped<TestScraperService>();
builder.Services.AddScoped<StudentProfileScraperService>();
builder.Services.AddScoped<DifferentGradeLinkScraperService>();
builder.Services.AddScoped<AbsenceScraperService>();
builder.Services.AddScoped<ScheduleTableScraperService>();
builder.Services.AddScoped<NewGradesScraperService>();
builder.Services.AddScoped<NewTestsScraperService>();

// singleton jer mora živjeti između zahtjeva i čuvati aktivne sesije u memoriji
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<LoginBruteForceProtection>();

// rate limiting po ip adresi - max 20 zahtjeva u minuti
// štiti i naš server i e-dnevnik od preopterećenja
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(
        "perIp",
        context =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = 20,
                    QueueLimit = 0,
                }
            )
    );
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsync(
            "{\"error\": \"previše zahtjeva, pokušaj ponovo za minutu.\"}",
            cancellationToken
        );
    };
});

// hsts - forsira https, bez ovoga browser može slati plain http s lozinkom u bodiju
if (!builder.Environment.IsDevelopment())
{
    builder.Services.AddHsts(options =>
    {
        options.MaxAge = TimeSpan.FromDays(365);
        options.IncludeSubDomains = true;
    });
}

builder.Services.AddMemoryCache();

// --- PostgreSQL / EF Core ---
var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
string connectionString;
if (databaseUrl != null)
{
    // Heroku provides DATABASE_URL as postgres://user:password@host:port/database
    var uri = new Uri(databaseUrl);
    var userInfo = uri.UserInfo.Split(':');
    var dbPort = uri.Port == -1 ? 5432 : uri.Port;
    connectionString =
        $"Host={uri.Host};Port={dbPort};"
        + $"Database={uri.AbsolutePath.TrimStart('/')};"
        + $"Username={userInfo[0]};Password={userInfo[1]};"
        + $"SSL Mode=Require;Trust Server Certificate=true";
}
else
{
    connectionString = builder.Configuration.GetConnectionString("DefaultConnection")!;
}
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

// --- Firebase Admin SDK ---
// Heroku filesystem is ephemeral — never use FromFile(). Store JSON content as env var.
var serviceAccountJson = Environment.GetEnvironmentVariable("FIREBASE_SERVICE_ACCOUNT_JSON");
if (serviceAccountJson != null)
{
    try
    {
        FirebaseApp.Create(
            new AppOptions { Credential = GoogleCredential.FromJson(serviceAccountJson) }
        );
    }
    catch (Exception ex)
    {
        Console.WriteLine(
            $"[Firebase] Failed to initialize: {ex.Message}. Push notifications will be disabled."
        );
    }
}

// --- Stripe ---
// isključeno dok ne trebamo plaćanja; vrati ovaj blok i postavi STRIPE_SECRET_KEY kad se Stripe opet uvodi.
// PaymentController dohvaća StripeClient preko GetService, pa bez njega samo plaćanja ne rade.
// env var takes priority; fall back to appsettings.Development.json for local dev
// var stripeKey = Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY")
//     ?? builder.Configuration["Stripe:SecretKey"];
// if (stripeKey is null && !builder.Environment.IsDevelopment())
//     throw new InvalidOperationException("STRIPE_SECRET_KEY environment variable is not set.");
// if (stripeKey is not null)
//     builder.Services.AddSingleton(new StripeClient(stripeKey));

// --- Firestore ---
if (serviceAccountJson != null)
{
    try
    {
        using var doc = System.Text.Json.JsonDocument.Parse(serviceAccountJson);
        var projectId = doc.RootElement.GetProperty("project_id").GetString()!;
        var firestoreDb = new FirestoreDbBuilder
        {
            ProjectId = projectId,
            Credential = Google.Apis.Auth.OAuth2.GoogleCredential.FromJson(serviceAccountJson),
        }.Build();
        builder.Services.AddSingleton(firestoreDb);
    }
    catch (Exception ex)
    {
        Console.WriteLine(
            $"[Firestore] Failed to initialize: {ex.Message}. Firestore writes will be skipped."
        );
    }
}

// cors: u developmentu dopuštamo sve origine (swagger ui radi iz browsera)
// u produkciji ne dopuštamo nijedan origin - browseri su blokirani, postman nije jer ne šalje Origin header
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(options =>
        options.AddDefaultPolicy(policy =>
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()
        )
    );
}
else
{
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins())); // nema dopuštenih origina = browseri dobivaju CORS grešku
}
// brojanje zahtjeva prema CARNET-u + dnevni sažetak u logu
builder.Services.AddSingleton(CarnetRequestStats.Shared);
builder.Services.AddHostedService<E_Dnevnik_API.Services.CarnetRequestStatsReporter>();

builder.Services.AddScoped<E_Dnevnik_API.Services.CacheService>();
builder.Services.AddScoped<E_Dnevnik_API.Services.FcmService>();

builder.Services.AddHttpClient<E_Dnevnik_API.Services.TaskGenerationService>();
builder.Services.AddScoped<E_Dnevnik_API.Services.TaskGenerationService>();

builder.Services.AddScoped<E_Dnevnik_API.Services.GradeChangeDetectionService>();

// --- v2: POST /v2/sync (kolačić s mobitela -> self-hosted Supabase) ---
// bez ConnectionStrings:Supabase app se i dalje diže, a /v2/sync vraća 503
var supabaseConnection = builder.Configuration.GetConnectionString("Supabase");
if (!string.IsNullOrWhiteSpace(supabaseConnection))
    // omotano u SupabaseDb: EF Core (UseNpgsql) bi inače uzeo NpgsqlDataSource iz DI-ja za staru bazu
    builder.Services.AddSingleton(_ => new E_Dnevnik_API.V2.Sync.SupabaseDb(
        Npgsql.NpgsqlDataSource.Create(supabaseConnection)
    ));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(
    E_Dnevnik_API.V2.Sync.SupabaseAuthClient.HttpClientName,
    c => c.Timeout = TimeSpan.FromSeconds(10)
);
builder.Services.AddSingleton<E_Dnevnik_API.V2.Sync.ISupabaseAuthClient, E_Dnevnik_API.V2.Sync.SupabaseAuthClient>();
builder.Services.AddSingleton<E_Dnevnik_API.V2.Sync.ISyncRepository, E_Dnevnik_API.V2.Sync.SyncRepository>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Sync.IEdnevnikSyncScraper, E_Dnevnik_API.V2.Sync.EdnevnikSyncScraper>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Sync.ISyncService, E_Dnevnik_API.V2.Sync.SyncService>();
// --- v2: POST /v2/identity (srednjoškolac; sol za hash u Identity:Salt / env Identity__Salt) ---
builder.Services.AddSingleton<E_Dnevnik_API.V2.Identity.IIdentityRepository, E_Dnevnik_API.V2.Identity.IdentityRepository>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Identity.IEdnevnikIdentityScraper, E_Dnevnik_API.V2.Identity.EdnevnikIdentityScraper>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Identity.IIdentityService, E_Dnevnik_API.V2.Identity.IdentityService>();

// --- v2: POST /v2/ai/ask ("Pitaj Josu"; model iza Ai__BaseUrl, ključ u Ai__ApiKey) ---
// bez Ai__ApiKey ili Supabasea app se diže, a /v2/ai/ask vraća 503 not_configured
builder.Services.Configure<E_Dnevnik_API.V2.Ai.AiOptions>(builder.Configuration.GetSection("Ai"));
builder.Services.AddHttpClient(E_Dnevnik_API.V2.Ai.AiChatClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(100));
builder.Services.AddSingleton<E_Dnevnik_API.V2.Ai.IAiRepository, E_Dnevnik_API.V2.Ai.AiRepository>();
builder.Services.AddSingleton<E_Dnevnik_API.V2.Ai.IAiChatClient, E_Dnevnik_API.V2.Ai.AiChatClient>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Ai.IAskService, E_Dnevnik_API.V2.Ai.AskService>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Ai.IPhotoService, E_Dnevnik_API.V2.Ai.PhotoService>();
builder.Services.AddSingleton<E_Dnevnik_API.V2.Ai.IExplainRepository, E_Dnevnik_API.V2.Ai.ExplainRepository>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Ai.IExplainService, E_Dnevnik_API.V2.Ai.ExplainService>();
builder.Services.AddSingleton<E_Dnevnik_API.V2.Ai.IHomeworkRepository, E_Dnevnik_API.V2.Ai.HomeworkRepository>();
builder.Services.AddScoped<E_Dnevnik_API.V2.Ai.IHomeworkService, E_Dnevnik_API.V2.Ai.HomeworkService>();
// teme iz zbirke za bilješke uz niske ocjene i naslove ispita (pametno učenje), samo uz AI pristanak
builder.Services.AddSingleton<E_Dnevnik_API.V2.Ai.ITopicMatchRepository, E_Dnevnik_API.V2.Ai.TopicMatchRepository>();
builder.Services.AddHostedService<E_Dnevnik_API.V2.Ai.TopicMatchWorker>();

// --- v2: push obavijesti (public.notifications -> FCM, projekt odlikas-v2) ---
// bez Supabasea ili FIREBASE_V2_CREDENTIALS_FILE / FIREBASE_V2_SERVICE_ACCOUNT_JSON radnik se samo ugasi
builder.Services.AddSingleton<E_Dnevnik_API.V2.Push.IPushRepository, E_Dnevnik_API.V2.Push.PushRepository>();
builder.Services.AddSingleton<E_Dnevnik_API.V2.Push.IPushSender, E_Dnevnik_API.V2.Push.FcmPushSender>();
builder.Services.AddHostedService<E_Dnevnik_API.V2.Push.PushWorker>();
// tihi 'kid_sync' push djetetovu mobitelu čim roditelj nešto promijeni (public.device_sync_signals, T9)
builder.Services.AddSingleton<E_Dnevnik_API.V2.Push.ISyncSignalRepository, E_Dnevnik_API.V2.Push.SyncSignalRepository>();
builder.Services.AddHostedService<E_Dnevnik_API.V2.Push.SyncSignalWorker>();

// --- v2: e-mailovi (public.email_outbox -> Resend; privola roditelja za srednjoškolca, Q381) ---
// bez Supabasea ili RESEND_API_KEY radnik zapiše upozorenje i ugasi se; redovi čekaju u bazi
builder.Services.AddHttpClient(
    E_Dnevnik_API.V2.Email.ResendEmailSender.HttpClientName,
    c => c.Timeout = TimeSpan.FromSeconds(15)
);
builder.Services.AddSingleton<E_Dnevnik_API.V2.Email.IEmailOutboxRepository, E_Dnevnik_API.V2.Email.EmailOutboxRepository>();
builder.Services.AddSingleton<E_Dnevnik_API.V2.Email.IEmailSender, E_Dnevnik_API.V2.Email.ResendEmailSender>();
builder.Services.AddHostedService<E_Dnevnik_API.V2.Email.EmailWorker>();

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.AddSecurityDefinition(
        "Bearer",
        new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "token",
            In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        }
    );
    c.AddSecurityRequirement(
        new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
        {
            {
                new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                {
                    Reference = new Microsoft.OpenApi.Models.OpenApiReference
                    {
                        Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                        Id = "Bearer",
                    },
                },
                Array.Empty<string>()
            },
        }
    );
});

var app = builder.Build();

// CarnetGuard: kill switch, globalni limit i circuit breaker za sve zahtjeve prema ocjene.skole.hr
// postavke iz sekcije "Carnet" (env Carnet__Enabled=false + restart = nijedan zahtjev prema CARNET-u)
var carnetOptions = app.Configuration.GetSection("Carnet").Get<CarnetGuardOptions>() ?? new CarnetGuardOptions();
var carnetLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<CarnetGuard>();
CarnetGuard.UseShared(new CarnetGuard(carnetOptions, TimeProvider.System, CarnetRequestStats.Shared, carnetLogger));
if (!carnetOptions.Enabled)
    carnetLogger.LogWarning("[CARNET] kill switch uključen: nijedan zahtjev ne ide prema e-Dnevniku.");
else
    carnetLogger.LogInformation(
        "[CARNET] guard: najviše {Rps} zahtjeva/s, breaker {Threshold} grešaka u {Window} s, pauza {Pause} min.",
        carnetOptions.MaxRequestsPerSecond,
        carnetOptions.FailureThreshold,
        carnetOptions.FailureWindow.TotalSeconds,
        carnetOptions.Pause.TotalMinutes
    );

// auto-migrate on startup — simpler than manual heroku run for this setup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
}

// heroku terminira TLS na load balanceru - bez ovoga UseHttpsRedirection bi redirectao na krivi port
app.UseForwardedHeaders(
    new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    }
);

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    // u produkciji hvata sve unhandled exceptione i vraća generički 500 bez stack tracea
    app.UseExceptionHandler(errorApp =>
    {
        errorApp.Run(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"error\": \"interna greška servera.\"}");
        });
    });
    app.UseHsts();
}

// security headers - štite od uobičajenih web napada
app.Use(
    async (context, next) =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Permitted-Cross-Domain-Policies"] = "none";
        // csp: api ne servira html pa možemo zabraniti sve osim same-origin json odgovora
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'";
        await next();
    }
);

app.UseCors();

app.UseHttpsRedirection();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers().RequireRateLimiting("perIp");

// health check - heroku i monitoring alati mogu provjeriti je li app živa
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();
