using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using E_Dnevnik_API.V2.Sync;

namespace E_Dnevnik_API.V2.Ai
{
    // jedna otvorena provjera: bilješka uz nisku ocjenu ili naslov ispita i teme tog predmeta i razreda
    // (public.take_topic_checks, migracija 20261208000100_topic_ai.sql u Odlikas_Mobilna_v2)
    public record TopicCheck(string Kind, Guid RefId, Guid FamilyId, string Subject, int Grade, string Text, IReadOnlyList<string> Topics);

    public interface ITopicMatchRepository
    {
        bool IsConfigured { get; }
        Task<IReadOnlyList<TopicCheck>> TakeAsync(int limit, CancellationToken ct);

        // null tema = nijedna ne odgovara; vraća temu koju je baza zadržala
        Task<string?> FinishAsync(TopicCheck check, string? topic, string model, CancellationToken ct);
    }

    // pitanje za mali model: odabrati jednu temu s popisa, po broju
    public static class TopicMatchPrompt
    {
        public const int MaxTextLength = 300;

        public const string System =
            "Razvrstavaš bilješke učitelja iz e-Dnevnika u teme iz zbirke zadataka za osnovnu i srednju školu. "
            + "Odgovaraš samo JSON-om, bez objašnjenja.";

        public static string Instruction(TopicCheck c)
        {
            var sb = new StringBuilder();
            sb.Append("Predmet: ").Append(c.Subject).Append(", ").Append(c.Grade).Append(". razred\n");
            sb.Append(c.Kind == "test" ? "Naslov ispita: \"" : "Bilješka uz ocjenu: \"");
            sb.Append(Clip(c.Text)).Append("\"\n\nTeme:\n");
            for (var i = 0; i < c.Topics.Count; i++)
                sb.Append(i + 1).Append(". ").Append(c.Topics[i]).Append('\n');
            sb.Append(
                "\nKoja tema iz popisa najbolje odgovara gradivu iz bilješke? Ako nijedna jasno ne odgovara, "
                    + "ili bilješka ne govori o gradivu (npr. \"nije napisao zadaću\", \"usmeno\"), odgovori 0.\n"
            );
            sb.Append("Odgovori točno ovako: {\"broj\": N}");
            return sb.ToString();
        }

        private static string Clip(string text)
        {
            var t = text.Replace('"', '\'').Replace('\n', ' ').Trim();
            return t.Length <= MaxTextLength ? t : t[..MaxTextLength];
        }
    }

    public static class TopicMatchParser
    {
        // (true, tema) ili (true, null) = nijedna; (false, _) = nečitljiv odgovor, provjera ide ponovno
        public static (bool Ok, string? Topic) Parse(string raw, IReadOnlyList<string> topics)
        {
            var start = raw.IndexOf('{');
            var end = raw.LastIndexOf('}');
            if (start < 0 || end <= start)
                return (false, null);
            JsonNode? number;
            try
            {
                number = (JsonNode.Parse(raw[start..(end + 1)]) as JsonObject)?["broj"];
            }
            catch (JsonException)
            {
                return (false, null);
            }
            int? n = number switch
            {
                JsonValue v when v.TryGetValue<int>(out var i) => i,
                JsonValue v when v.TryGetValue<string>(out var s) && int.TryParse(s, out var j) => j,
                _ => null,
            };
            if (n is null || n < 0 || n > topics.Count)
                return (false, null);
            return (true, n == 0 ? null : topics[n.Value - 1]);
        }
    }

    // čisti Npgsql kao uloga ednevnik_service
    public class TopicMatchRepository : ITopicMatchRepository
    {
        public const string TakeSql =
            "select kind, ref_id, family_id, subject, grade, text, topics::text from public.take_topic_checks($1)";
        public const string FinishSql = "select public.finish_topic_check($1, $2, $3, $4, $5)";

        private readonly NpgsqlDataSource? _db;

        public TopicMatchRepository(IServiceProvider services)
        {
            _db = services.GetService<SupabaseDb>()?.DataSource;
        }

        public bool IsConfigured => _db != null;

        private NpgsqlDataSource Db => _db ?? throw new InvalidOperationException("Supabase DB not configured.");

        public async Task<IReadOnlyList<TopicCheck>> TakeAsync(int limit, CancellationToken ct)
        {
            await using var cmd = Db.CreateCommand(TakeSql);
            cmd.Parameters.Add(new NpgsqlParameter { Value = limit });
            var rows = new List<TopicCheck>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var topics = JsonSerializer.Deserialize<List<string>>(r.GetString(6)) ?? new List<string>();
                rows.Add(new TopicCheck(r.GetString(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetInt16(4), r.GetString(5), topics));
            }
            return rows;
        }

        public async Task<string?> FinishAsync(TopicCheck check, string? topic, string model, CancellationToken ct)
        {
            await using var cmd = Db.CreateCommand(FinishSql);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = check.Kind });
            cmd.Parameters.Add(new NpgsqlParameter { Value = check.RefId });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = check.Text });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)topic ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = model });
            return await cmd.ExecuteScalarAsync(ct) as string;
        }
    }

    // svakih 5 min: teme za bilješke uz niske ocjene i naslove ispita koje riječi nisu prepoznale
    // (pametno učenje). Samo djeca s AI pristankom (to bira baza). Bez baze ili modela se ugasi.
    public class TopicMatchWorker : BackgroundService
    {
        public const string Feature = "topic";
        public const int BatchSize = 20;
        public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

        private readonly ITopicMatchRepository _repo;
        private readonly IAiChatClient _ai;
        private readonly IAiRepository _calls;
        private readonly ILogger<TopicMatchWorker> _logger;

        public TopicMatchWorker(ITopicMatchRepository repo, IAiChatClient ai, IAiRepository calls, ILogger<TopicMatchWorker> logger)
        {
            _repo = repo;
            _ai = ai;
            _calls = calls;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_repo.IsConfigured || !_ai.IsConfigured)
            {
                _logger.LogInformation("[teme] isključeno: nema baze ili AI ključa.");
                return;
            }
            using var timer = new PeriodicTimer(Interval);
            try
            {
                do
                {
                    try
                    {
                        while (await RunOnceAsync(stoppingToken) >= BatchSize && !stoppingToken.IsCancellationRequested) { }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning("[teme] krug nije uspio: {Type}: {Message}", ex.GetType().Name, ex.Message);
                    }
                } while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }

        // jedan krug; vraća broj uzetih provjera
        public async Task<int> RunOnceAsync(CancellationToken ct)
        {
            var checks = await _repo.TakeAsync(BatchSize, ct);
            int found = 0, none = 0, failed = 0;
            foreach (var check in checks)
            {
                var started = DateTime.UtcNow;
                AiCompletion reply;
                try
                {
                    reply = await _ai.WriteAsync(TopicMatchPrompt.System, TopicMatchPrompt.Instruction(check), ct);
                }
                catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
                {
                    // zahtjev ostaje uzet; nakon 10 min ide ponovno (najviše 3 puta)
                    failed++;
                    await LogAsync(check, "", false, 0, 0, started, ct);
                    continue;
                }
                var (ok, topic) = TopicMatchParser.Parse(reply.Content, check.Topics);
                await LogAsync(check, reply.Model, ok, reply.InputTokens, reply.OutputTokens, started, ct);
                if (!ok)
                {
                    failed++;
                    continue;
                }
                var kept = await _repo.FinishAsync(check, topic, reply.Model, ct);
                if (kept is null)
                    none++;
                else
                    found++;
            }
            if (checks.Count > 0)
                _logger.LogInformation(
                    "[teme] {Count} provjera: {Found} s temom, {None} bez, {Failed} neuspjelo.",
                    checks.Count,
                    found,
                    none,
                    failed
                );
            return checks.Count;
        }

        private Task LogAsync(TopicCheck c, string model, bool ok, int input, int output, DateTime started, CancellationToken ct) =>
            _calls.LogCallAsync(
                new AiCall(
                    c.FamilyId,
                    Feature,
                    string.IsNullOrEmpty(model) ? _ai.Provider : model,
                    ok,
                    0,
                    input,
                    output,
                    (int)(DateTime.UtcNow - started).TotalMilliseconds
                ),
                ct
            );
    }
}
