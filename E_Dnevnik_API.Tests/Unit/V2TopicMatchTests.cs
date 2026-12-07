using E_Dnevnik_API.V2.Ai;
using Microsoft.Extensions.Logging.Abstractions;

namespace E_Dnevnik_API.Tests.Unit;

// pametno učenje: a small model picks the bank topic a teacher's note or a test title names.
public class V2TopicMatchTests
{
    private static readonly string[] Topics = ["Skup prirodnih brojeva", "Djeljivost prirodnih brojeva", "Razlomci"];

    private static TopicCheck Check(string text = "Pismena provjera - zbrajanje i oduzimanje", string kind = "grade") =>
        new(kind, Guid.NewGuid(), Guid.NewGuid(), "Matematika", 5, text, Topics);

    [Theory]
    [InlineData("{\"broj\": 2}", "Djeljivost prirodnih brojeva")]
    [InlineData("Evo: {\"broj\": \"3\"}", "Razlomci")]
    [InlineData("{\"broj\": 0}", null)]
    public void ParsesTheNumber(string raw, string? topic)
    {
        Assert.Equal((true, topic), TopicMatchParser.Parse(raw, Topics));
    }

    [Theory]
    [InlineData("{\"broj\": 4}")]
    [InlineData("{\"broj\": -1}")]
    [InlineData("{\"tema\": \"Razlomci\"}")]
    [InlineData("Razlomci")]
    [InlineData("{broj: }")]
    public void AnythingElseIsUnreadable(string raw)
    {
        Assert.False(TopicMatchParser.Parse(raw, Topics).Ok);
    }

    [Fact]
    public void PromptNumbersTheTopicsAndCarriesTheNoteOnly()
    {
        var p = TopicMatchPrompt.Instruction(Check("Ispit \"razlomci\"\nnovi red", "test"));
        Assert.Contains("Predmet: Matematika, 5. razred", p);
        Assert.Contains("Naslov ispita: \"Ispit 'razlomci' novi red\"", p);
        Assert.Contains("1. Skup prirodnih brojeva\n2. Djeljivost prirodnih brojeva\n3. Razlomci\n", p);
        Assert.Contains("{\"broj\": N}", p);
        Assert.Contains("Bilješka uz ocjenu", TopicMatchPrompt.Instruction(Check()));
    }

    [Fact]
    public void LongNotesAreClipped()
    {
        var p = TopicMatchPrompt.Instruction(Check(new string('a', 1000)));
        Assert.Contains(new string('a', TopicMatchPrompt.MaxTextLength) + "\"", p);
        Assert.DoesNotContain(new string('a', TopicMatchPrompt.MaxTextLength + 1), p);
    }

    private sealed class FakeRepo : ITopicMatchRepository
    {
        public List<TopicCheck> Due = new();
        public readonly List<(TopicCheck Check, string? Topic, string Model)> Finished = new();
        public bool IsConfigured => true;

        public Task<IReadOnlyList<TopicCheck>> TakeAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TopicCheck>>(Due.Take(limit).ToList());

        public Task<string?> FinishAsync(TopicCheck check, string? topic, string model, CancellationToken ct)
        {
            Finished.Add((check, topic, model));
            return Task.FromResult(topic);
        }
    }

    private sealed class FakeCalls : IAiRepository
    {
        public readonly List<AiCall> Logged = new();
        public bool IsConfigured => true;

        public Task LogCallAsync(AiCall call, CancellationToken ct)
        {
            Logged.Add(call);
            return Task.CompletedTask;
        }

        public Task<Asker?> GetAskerAsync(Guid authUserId, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> CountQuestionsAsync(Guid childId, DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ChatTurn>> RecentAsync(Guid childId, DateTimeOffset since, int limit, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SaveAsync(Asker asker, string question, AskMessage answer, CancellationToken ct) => throw new NotSupportedException();
        public Task<PhotoHelpRules> GetPhotoRulesAsync(Guid childId, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> CountPhotosAsync(Guid childId, DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> SavePhotoAsync(Asker asker, string subject, PhotoResult result, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FakeAi : IAiChatClient
    {
        public Queue<object> Replies = new();
        public readonly List<string> Asked = new();
        public bool IsConfigured => true;
        public string Provider => "test";

        public Task<AiCompletion> WriteAsync(string system, string instruction, CancellationToken ct)
        {
            Asked.Add(instruction);
            return Replies.Dequeue() switch
            {
                Exception e => Task.FromException<AiCompletion>(e),
                string s => Task.FromResult(new AiCompletion(s, 300, 8, "qwen")),
                _ => throw new InvalidOperationException(),
            };
        }

        public Task<AiReply> AskAsync(string system, IReadOnlyList<ChatTurn> history, string question, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<AiCompletion> ReadImageAsync(string system, string instruction, byte[] image, string mime, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<AiCompletion> ReadImagesAsync(string system, string instruction, IReadOnlyList<(byte[] Bytes, string Mime)> images, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task ARoundWritesTopicsAndNonesAndLeavesFailuresForLater()
    {
        var repo = new FakeRepo { Due = { Check(), Check("usmeno"), Check("x"), Check("y") } };
        var ai = new FakeAi();
        ai.Replies.Enqueue("{\"broj\": 1}");
        ai.Replies.Enqueue("{\"broj\": 0}");
        ai.Replies.Enqueue(new HttpRequestException("down"));
        ai.Replies.Enqueue("ne znam");
        var calls = new FakeCalls();
        var worker = new TopicMatchWorker(repo, ai, calls, NullLogger<TopicMatchWorker>.Instance);

        Assert.Equal(4, await worker.RunOnceAsync(CancellationToken.None));

        Assert.Equal(2, repo.Finished.Count);
        Assert.Equal("Skup prirodnih brojeva", repo.Finished[0].Topic);
        Assert.Equal("qwen", repo.Finished[0].Model);
        Assert.Null(repo.Finished[1].Topic);
        Assert.Equal(new[] { true, true, false, false }, calls.Logged.Select(c => c.Ok));
        Assert.All(calls.Logged, c => Assert.Equal("topic", c.Feature));
        Assert.Equal(repo.Due[0].FamilyId, calls.Logged[0].FamilyId);
    }

    [Fact]
    public void SqlCallsTheDatabaseFunctions()
    {
        Assert.Contains("public.take_topic_checks($1)", TopicMatchRepository.TakeSql);
        Assert.Contains("public.finish_topic_check($1, $2, $3, $4, $5)", TopicMatchRepository.FinishSql);
    }
}
