using E_Dnevnik_API.V2.Push;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace E_Dnevnik_API.Tests.Unit;

public class V2PushTests
{
    private static readonly Guid Family = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OtherFamily = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Child = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid Mama = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Tata = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid Phone = Guid.Parse("dddddddd-0000-0000-0000-000000000001");

    private static PendingPush Grade(
        string subject = "Matematika",
        short value = 5,
        string? note = "Odličan odgovor",
        string? element = "Usmeno",
        Guid? parent = null,
        string type = PushPlanner.NewGrade
    ) => new(Guid.NewGuid(), Family, parent, Child, type, "Ema", subject, value, note, element);

    private static readonly PushRecipient MamaR = new(RecipientKind.Parent, Mama, Family, null, "mama-fid");
    private static readonly PushRecipient TataR = new(RecipientKind.Parent, Tata, Family, null, "tata-fid");
    private static readonly PushRecipient KidR = new(RecipientKind.Device, Phone, Family, Child, "kid-fid");
    private static readonly PushRecipient Stranger = new(RecipientKind.Parent, Guid.NewGuid(), OtherFamily, null, "x-fid");
    private static readonly PushRecipient[] All = { MamaR, TataR, KidR, Stranger };

    // --- recipients ---

    [Fact]
    public void FamilyWideRowGoesToEveryParentAndTheKidPhone()
    {
        var who = PushPlanner.RecipientsOf(Grade(value: 2), All).Select(r => r.Token).ToList();
        Assert.Equal(new[] { "mama-fid", "tata-fid", "kid-fid" }, who);
    }

    [Fact]
    public void RowForOneParentGoesOnlyToThatParent()
    {
        var who = PushPlanner.RecipientsOf(Grade(value: 2, parent: Tata), All).Select(r => r.Token).ToList();
        Assert.Equal(new[] { "tata-fid" }, who);
    }

    [Fact]
    public void UnknownTypesAreNotPlanned()
    {
        Assert.Empty(PushPlanner.Plan(new[] { Grade(type: "agreement_change") }, All, details: true));
    }

    [Fact]
    public void HelpRequestGoesOnlyToParentsWithoutNamesByDefault()
    {
        var help = Grade(type: PushPlanner.HelpRequest, note: null, element: null);
        var plan = PushPlanner.Plan(new[] { help }, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.All(plan, p => Assert.Equal("Dijete treba pomoć", p.Title));
        Assert.Equal("help_request", plan[0].Data["type"]);
        var detailed = PushPlanner.Plan(new[] { help }, All, details: true);
        Assert.Equal("Ema treba pomoć", detailed[0].Title);
    }

    [Fact]
    public void PhotoTaskGoesOnlyToParentsWithoutNamesByDefault()
    {
        var photo = Grade(type: PushPlanner.PhotoTask, note: null, element: null);
        var plan = PushPlanner.Plan(new[] { photo }, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.All(plan, p => Assert.Equal("Slikan zadatak", p.Title));
        Assert.DoesNotContain("Ema", plan[0].Body);
        Assert.Equal("photo_task", plan[0].Data["type"]);
        Assert.Equal("Ema · slikan zadatak", PushPlanner.Plan(new[] { photo }, All, details: true)[0].Title);
    }

    [Fact]
    public void TamperGoesOnlyToThatParentWithoutNamesByDefault()
    {
        var tamper = Grade(type: PushPlanner.Tamper, note: null, element: null, parent: Mama);
        var plan = PushPlanner.Plan(new[] { tamper }, All, details: false);
        Assert.Equal(new[] { "mama-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Odlikaš je isključen", plan[0].Title);
        Assert.DoesNotContain("Ema", plan[0].Body);
        Assert.Equal("tamper", plan[0].Data["type"]);
        Assert.Equal(Child.ToString(), plan[0].Data["child_id"]);
        var detailed = PushPlanner.Plan(new[] { tamper }, All, details: true);
        Assert.Equal("Odlikaš je isključen na mobitelu (Ema)", detailed[0].Title);
    }

    [Fact]
    public void WithDetailsTwoChildrensGradesAreNotMerged()
    {
        var ema = Grade(value: 1);
        var luka = Grade(subject: "Hrvatski", value: 2) with { ChildId = Guid.NewGuid(), ChildFirstName = "Luka" };
        var plan = PushPlanner.Plan(new[] { ema, luka }, new[] { MamaR }, details: true);
        Assert.Equal(2, plan.Count);
        Assert.Contains(plan, p => p.Title.StartsWith("Ema"));
        Assert.Contains(plan, p => p.Title.StartsWith("Luka"));
        // without details the text has no names, so one push is fine
        Assert.Single(PushPlanner.Plan(new[] { ema, luka }, new[] { MamaR }, details: false));
    }

    [Fact]
    public void OnlyRowsWhosePushesAllFailedTemporarilyWaitForTheNextRound()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        OutgoingPush Push(string token, params Guid[] ids) =>
            new(token, RecipientKind.Parent, "t", "b", new Dictionary<string, string>(), ids);
        var pushes = new[] { Push("m", a, b), Push("t", b), Push("k", c) };
        var results = new[]
        {
            new SendResult("m", SendStatus.Retry),
            new SendResult("t", SendStatus.Sent),
            new SendResult("k", SendStatus.Retry),
        };
        var retry = PushWorker.RetryRows(pushes, results);
        Assert.Equal(new[] { a, c }.OrderBy(x => x), retry.OrderBy(x => x));
    }

    [Fact]
    public void PhoneSilentGoesOnlyToThatParentWithoutNamesByDefault()
    {
        var silent = Grade(type: PushPlanner.PhoneSilent, note: null, element: null, parent: Mama);
        var plan = PushPlanner.Plan(new[] { silent }, All, details: false);
        Assert.Equal(new[] { "mama-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Mobitel se ne javlja", plan[0].Title);
        Assert.DoesNotContain("Ema", plan[0].Body);
        Assert.Equal("phone_silent", plan[0].Data["type"]);
        var detailed = PushPlanner.Plan(new[] { silent }, All, details: true);
        Assert.Equal("Mobitel (Ema) se ne javlja", detailed[0].Title);
    }

    [Fact]
    public void TimeAddedGoesOnlyToTheKidPhone()
    {
        var added = Grade(type: PushPlanner.TimeAdded, subject: null!, value: 30, note: null, element: null);
        var plan = PushPlanner.Plan(new[] { added }, All, details: false);
        Assert.Equal(new[] { "kid-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Dodano ti je 30 min", plan[0].Title);
        Assert.Equal("time_added", plan[0].Data["type"]);
    }

    [Fact]
    public void AgreementAcceptedAndTestTomorrowGoOnlyToTheKidPhone()
    {
        var accepted = PushPlanner.Plan(new[] { Row(PushPlanner.AgreementAccepted) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, accepted.Select(p => p.Token));
        Assert.Equal("Dogovor je promijenjen", accepted[0].Title);
        var proposed = PushPlanner.Plan(new[] { Row(PushPlanner.AgreementProposed) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, proposed.Select(p => p.Token));
        Assert.Equal("Novi prijedlog dogovora", proposed[0].Title);
        Assert.All(proposed, NoPrivateText);
        var test = PushPlanner.Plan(new[] { Row(PushPlanner.TestTomorrow, subject: 7) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, test.Select(p => p.Token));
        Assert.Equal("Sutra imaš provjeru", test[0].Title);
        Assert.Equal("7", test[0].Data["subject_id"]);
        Assert.All(test, NoPrivateText);
        var two = PushPlanner.Plan(new[] { Row(PushPlanner.TestTomorrow), Row(PushPlanner.TestTomorrow) }, All, details: false);
        Assert.Equal("Sutra imaš 2 provjere", Assert.Single(two).Title);
    }

    private static readonly Guid Request = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");

    private static PendingPush Ask(string type, short? value = 30, Guid? request = null) =>
        new(Guid.NewGuid(), Family, null, Child, type, "Ema", null, value, null, null, request ?? Request);

    [Fact]
    public void TimeRequestGoesOnlyToParentsWithoutNamesByDefault()
    {
        var plan = PushPlanner.Plan(new[] { Ask(PushPlanner.TimeRequest) }, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.All(plan, p => Assert.Equal("Dijete traži još vremena", p.Title));
        Assert.All(plan, p => Assert.Equal("Otvori Odlikaš.", p.Body));
        Assert.All(plan, p => Assert.DoesNotContain("Ema", p.Title + p.Body));
        Assert.Equal("time_request", plan[0].Data["type"]);
        Assert.Equal(Request.ToString(), plan[0].Data["request_id"]);
        Assert.Equal(Child.ToString(), plan[0].Data["child_id"]);
        var detailed = PushPlanner.Plan(new[] { Ask(PushPlanner.TimeRequest) }, All, details: true);
        Assert.Equal("Ema traži 30 min", detailed[0].Title);
    }

    [Fact]
    public void TwoTimeRequestsMergeAndOpenObavijesti()
    {
        var rows = new[] { Ask(PushPlanner.TimeRequest), Ask(PushPlanner.TimeRequest, request: Guid.NewGuid()) };
        var plan = PushPlanner.Plan(rows, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.Equal(2, plan[0].Notifications.Count);
        Assert.False(plan[0].Data.ContainsKey("request_id"));
    }

    [Fact]
    public void TimeDeclinedGoesOnlyToTheKidPhoneWithoutTheOutcome()
    {
        var plan = PushPlanner.Plan(new[] { Ask(PushPlanner.TimeDeclined, value: null) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Roditelj je odgovorio", plan[0].Title);
        Assert.DoesNotContain("odbi", plan[0].Title + plan[0].Body);
        Assert.Equal("time_declined", plan[0].Data["type"]);
        Assert.Equal(Request.ToString(), plan[0].Data["request_id"]);
    }

    [Fact]
    public void TimeRequestTypesAreClaimed()
    {
        Assert.Contains(PushPlanner.TimeRequest, PushPlanner.KnownTypes);
        Assert.Contains(PushPlanner.TimeDeclined, PushPlanner.KnownTypes);
        Assert.Contains("request_id", PushRepository.ClaimSql);
    }

    private static readonly Guid GradeRow = Guid.Parse("ffffffff-0000-0000-0000-000000000001");

    [Fact]
    public void OneGradeCarriesItsSubjectAndGradeIds()
    {
        var g = Grade() with { SubjectId = 7, GradeId = GradeRow };
        var plan = PushPlanner.Plan(new[] { g }, All, details: false);
        Assert.All(plan, p => Assert.Equal("7", p.Data["subject_id"]));
        Assert.All(plan, p => Assert.Equal(GradeRow.ToString(), p.Data["grade_id"]));
        Assert.All(plan, p => Assert.Equal(Child.ToString(), p.Data["child_id"]));
        // D213: the ids are only in data, never in the text
        Assert.All(plan, p => Assert.Equal("Nova ocjena", p.Title));
    }

    [Fact]
    public void SeveralGradesInOnePushHaveNoSubjectOrGradeId()
    {
        var rows = new[]
        {
            Grade() with { SubjectId = 7, GradeId = GradeRow },
            Grade() with { SubjectId = 8, GradeId = Guid.NewGuid() },
        };
        var plan = PushPlanner.Plan(rows, All, details: false);
        Assert.All(plan, p => Assert.False(p.Data.ContainsKey("subject_id")));
        Assert.All(plan, p => Assert.False(p.Data.ContainsKey("grade_id")));
    }

    [Fact]
    public void RowWithoutSubjectHasNoSubjectId()
    {
        var plan = PushPlanner.Plan(new[] { Ask(PushPlanner.TimeRequest) }, All, details: false);
        Assert.False(plan[0].Data.ContainsKey("subject_id"));
        Assert.False(plan[0].Data.ContainsKey("grade_id"));
    }

    [Fact]
    public void ClaimReadsSubjectAndGradeIdsFromThePayload()
    {
        Assert.Contains("(n.payload ->> 'subject_id')::smallint end, ", PushRepository.ClaimSql);
        Assert.Contains("(n.payload ->> 'grade_id')::uuid end, ", PushRepository.ClaimSql);
        Assert.Contains("(n.payload ->> 'advice_id')::uuid end, ", PushRepository.ClaimSql);
    }

    [Fact]
    public void GradesAndHelpRequestsAreSeparatePushes()
    {
        var plan = PushPlanner.Plan(new[] { Grade(value: 2), Grade(type: PushPlanner.HelpRequest) }, new[] { MamaR }, details: false);
        Assert.Equal(2, plan.Count);
        Assert.Equal(new[] { "Nova ocjena", "Dijete treba pomoć" }, plan.Select(p => p.Title));
    }

    // --- B1 / nov-build types ---

    private static PendingPush Row(string type, Guid? parent = null, short? subject = null, Guid? request = null, Guid? child = null) =>
        new(Guid.NewGuid(), Family, parent, child ?? Child, type, "Ema", null, null, null, null, request, subject);

    private static void NoPrivateText(OutgoingPush p)
    {
        Assert.DoesNotContain("Ema", p.Title + p.Body);
        Assert.DoesNotContain("Matematika", p.Title + p.Body);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(5, false)]
    public void ParentsGetOnlyLowGrades(short value, bool parents)
    {
        var who = PushPlanner.RecipientsOf(Grade(value: value), All).Select(r => r.Token).ToList();
        Assert.Contains("kid-fid", who);
        Assert.Equal(parents, who.Contains("mama-fid"));
        Assert.Equal(parents, who.Contains("tata-fid"));
    }

    [Fact]
    public void GradeWithoutValueGoesOnlyToTheKid()
    {
        var g = Grade() with { Value = null };
        Assert.Equal(new[] { "kid-fid" }, PushPlanner.RecipientsOf(g, All).Select(r => r.Token));
    }

    [Fact]
    public void GoalProposalGoesOnlyToTheKidWithItsSubject()
    {
        var plan = PushPlanner.Plan(new[] { Row(PushPlanner.GoalProposal, subject: 7) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Novi prijedlog cilja", plan[0].Title);
        Assert.Equal("Roditelj ti je predložio cilj. Otvori Odlikaš i pogledaj.", plan[0].Body);
        Assert.Equal("7", plan[0].Data["subject_id"]);
        NoPrivateText(plan[0]);
    }

    [Fact]
    public void GoalAnswerGoesOnlyToParentsWithTheChildId()
    {
        var plan = PushPlanner.Plan(new[] { Row(PushPlanner.GoalAnswer, subject: 7) }, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.All(plan, p => Assert.Equal("Odgovor na prijedlog cilja", p.Title));
        Assert.All(plan, p => Assert.Equal(Child.ToString(), p.Data["child_id"]));
        Assert.All(plan, NoPrivateText);
        var detailed = PushPlanner.Plan(new[] { Row(PushPlanner.GoalAnswer) }, All, details: true);
        Assert.Equal("Ema: odgovor na prijedlog cilja", detailed[0].Title);
    }

    [Fact]
    public void GoalSetAndWantedGoOnlyToParentsWithTheChildId()
    {
        var set = PushPlanner.Plan(new[] { Row(PushPlanner.GoalSet, subject: 7) }, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, set.Select(p => p.Token));
        Assert.All(set, p => Assert.Equal("Dijete si je postavilo cilj", p.Title));
        Assert.All(set, p => Assert.Equal(Child.ToString(), p.Data["child_id"]));
        Assert.All(set, NoPrivateText);
        var wanted = PushPlanner.Plan(new[] { Row(PushPlanner.GoalWanted, subject: 7) }, All, details: false);
        Assert.All(wanted, p => Assert.Equal("Dijete želi novi cilj", p.Title));
        Assert.All(wanted, p => Assert.Equal("Cilj vrijedi kad ga potvrdite. Otvorite Odlikaš.", p.Body));
        Assert.Equal("Ema: želi novi cilj", PushPlanner.Plan(new[] { Row(PushPlanner.GoalWanted) }, All, details: true)[0].Title);
        Assert.Equal("Ema: novi cilj", PushPlanner.Plan(new[] { Row(PushPlanner.GoalSet) }, All, details: true)[0].Title);
    }

    [Fact]
    public void MergedRowsOfTwoChildrenHaveNoChildId()
    {
        var rows = new[] { Row(PushPlanner.GoalAnswer), Row(PushPlanner.GoalAnswer, child: Guid.NewGuid()) };
        var plan = PushPlanner.Plan(rows, new[] { MamaR }, details: false);
        Assert.Single(plan);
        Assert.False(plan[0].Data.ContainsKey("child_id"));
    }

    [Fact]
    public void FreeDayRequestGoesOnlyToParentsWithTheRequestId()
    {
        var plan = PushPlanner.Plan(new[] { Row(PushPlanner.FreeDayRequest, request: Request) }, All, details: false);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.All(plan, p => Assert.Equal("Dijete traži slobodan dan", p.Title));
        Assert.All(plan, p => Assert.Equal("Otvorite Odlikaš i odgovorite.", p.Body));
        Assert.All(plan, p => Assert.Equal(Request.ToString(), p.Data["request_id"]));
        Assert.All(plan, p => Assert.Equal(Child.ToString(), p.Data["child_id"]));
        var detailed = PushPlanner.Plan(new[] { Row(PushPlanner.FreeDayRequest, request: Request) }, All, details: true);
        Assert.Equal("Ema traži slobodan dan", detailed[0].Title);
    }

    [Fact]
    public void FreeDayAnswersGoOnlyToTheKid()
    {
        var given = PushPlanner.Plan(new[] { Row(PushPlanner.FreeDayGiven) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, given.Select(p => p.Token));
        Assert.Equal("Roditelj ti je dao slobodan dan", given[0].Title);
        var declined = PushPlanner.Plan(new[] { Row(PushPlanner.FreeDayDeclined, request: Request) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, declined.Select(p => p.Token));
        Assert.Equal("Roditelj je odgovorio", declined[0].Title);
        Assert.DoesNotContain("odbi", declined[0].Title + declined[0].Body);
    }

    [Fact]
    public void AbsenceGoesOnlyToParentsWithTheChildId()
    {
        var plan = PushPlanner.Plan(new[] { Row(PushPlanner.Absence) }, All, details: true);
        Assert.Equal(new[] { "mama-fid", "tata-fid" }, plan.Select(p => p.Token));
        Assert.All(plan, p => Assert.Equal("Izostanak čeka opravdanje", p.Title));
        Assert.All(plan, p => Assert.Equal("Dodirnite za datum i opravdanje u e-Dnevniku.", p.Body));
        Assert.All(plan, p => Assert.Equal(Child.ToString(), p.Data["child_id"]));
        Assert.All(plan, NoPrivateText);
        var three = PushPlanner.Plan(new[] { Row(PushPlanner.Absence), Row(PushPlanner.Absence), Row(PushPlanner.Absence) },
            new[] { MamaR }, details: false);
        Assert.Equal("3 izostanka čekaju opravdanje", three.Single().Title);
    }

    [Theory]
    [InlineData(1, "Izostanak čeka opravdanje")]
    [InlineData(2, "2 izostanka čekaju opravdanje")]
    [InlineData(5, "5 izostanaka čeka opravdanje")]
    [InlineData(12, "12 izostanaka čeka opravdanje")]
    [InlineData(21, "21 izostanak čeka opravdanje")]
    public void AbsencePlural(int n, string text) => Assert.Equal(text, PushPlanner.AbsenceTitle(n));

    [Fact]
    public void FamilySharingGuideGoesOnlyToThatParent()
    {
        var plan = PushPlanner.Plan(new[] { Row(PushPlanner.FamilySharingGuide, parent: Tata) }, All, details: false);
        Assert.Equal(new[] { "tata-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Postavite Obiteljsko dijeljenje", plan[0].Title);
        NoPrivateText(plan[0]);
        var detailed = PushPlanner.Plan(new[] { Row(PushPlanner.FamilySharingGuide, parent: Tata) }, All, details: true);
        Assert.Equal("Ema: postavite Obiteljsko dijeljenje", detailed[0].Title);
    }

    [Fact]
    public void HsUnlinkedGoesOnlyToThatParentWithoutAName()
    {
        var plan = PushPlanner.Plan(new[] { Row(PushPlanner.HsUnlinked, parent: Mama) }, All, details: true);
        Assert.Equal(new[] { "mama-fid" }, plan.Select(p => p.Token));
        Assert.Equal("Dijeljenje je prekinuto", plan[0].Title);
        NoPrivateText(plan[0]);
    }

    [Theory]
    [InlineData(PushPlanner.HsParentLinked, "Roditelj je prihvatio poziv")]
    [InlineData(PushPlanner.HsInviteDeclined, "Roditelj je odgovorio")]
    [InlineData(PushPlanner.HsConsentConfirmed, "Roditelj je potvrdio privolu")]
    [InlineData(PushPlanner.HsConsentDeclined, "Roditelj je odgovorio")]
    public void StudentAnswersGoOnlyToTheStudentsPhone(string type, string title)
    {
        var plan = PushPlanner.Plan(new[] { Row(type) }, All, details: true);
        Assert.Equal(new[] { "kid-fid" }, plan.Select(p => p.Token));
        Assert.Equal(title, plan[0].Title);
        Assert.Equal(type, plan[0].Data["type"]);
    }

    [Fact]
    public void EveryTypeTheAppInsertsHasAText()
    {
        foreach (var type in PushPlanner.KnownTypes)
        {
            var (title, body) = PushPlanner.Text(new[] { Row(type) }, RecipientKind.Parent, details: false);
            Assert.False(string.IsNullOrWhiteSpace(title), type);
            Assert.False(string.IsNullOrWhiteSpace(body), type);
            Assert.DoesNotContain("Ema", title + body);
        }
    }

    // --- text ---

    [Fact]
    public void DetailedKidText()
    {
        var (title, body) = PushPlanner.Text(new[] { Grade() }, RecipientKind.Device, details: true);
        Assert.Equal("Nova ocjena: Matematika 5", title);
        Assert.Equal("Odličan odgovor", body);
    }

    [Fact]
    public void DetailedParentTextHasTheChildsName()
    {
        var (title, _) = PushPlanner.Text(new[] { Grade() }, RecipientKind.Parent, details: true);
        Assert.Equal("Ema: nova ocjena – Matematika 5", title);
    }

    [Fact]
    public void BodyFallsBackToTheGradingElementWithoutSchoolCode()
    {
        var g = Grade(note: "  ", element: "0012  Motorička   postignuća");
        Assert.Equal("Motorička postignuća", PushPlanner.BodyOf(g));
    }

    [Fact]
    public void PrivateTextHasNoGradeSubjectOrName()
    {
        var (title, body) = PushPlanner.Text(new[] { Grade() }, RecipientKind.Parent, details: false);
        Assert.Equal("Nova ocjena", title);
        Assert.DoesNotContain("Ema", title + body);
        Assert.DoesNotContain("Matematika", title + body);
        Assert.DoesNotContain("5", title + body);
    }

    [Fact]
    public void SeveralGradesForOnePhoneBecomeOnePush()
    {
        var rows = new[] { Grade(value: 2), Grade("Fizika", 1), Grade("Kemija", 3) };
        var pushes = PushPlanner.Plan(rows, All, details: true);
        Assert.Equal(3, pushes.Count); // mama, tata, kid
        var kid = pushes.Single(p => p.Token == "kid-fid");
        Assert.Equal("3 nove ocjene", kid.Title);
        Assert.Equal("Matematika 2, Fizika 1, Kemija 3", kid.Body);
        Assert.Equal(3, kid.Notifications.Count);
        // B1: parents get only the 1s and 2s
        var mama = pushes.Single(p => p.Token == "mama-fid");
        Assert.Equal("Ema: 2 nove ocjene", mama.Title);
        Assert.Equal(2, mama.Notifications.Count);
        Assert.Equal("3", kid.Data["count"]);
        Assert.Equal(Child.ToString(), kid.Data["child_id"]);
    }

    [Theory]
    [InlineData(1, "1 nova ocjena")]
    [InlineData(2, "2 nove ocjene")]
    [InlineData(4, "4 nove ocjene")]
    [InlineData(5, "5 novih ocjena")]
    [InlineData(11, "11 novih ocjena")]
    [InlineData(12, "12 novih ocjena")]
    [InlineData(21, "21 nova ocjena")]
    [InlineData(22, "22 nove ocjene")]
    public void CroatianPlural(int n, string text) => Assert.Equal(text, PushPlanner.CountTitle(n));

    // --- pametne preporuke ---

    private static PendingPush Advice(string type, string? text = null, string? word = null) =>
        new(Guid.NewGuid(), Family, null, Child, type, "Ema", "Matematika", null, null, null, null, 1, null,
            AdviceId, text, word);

    private static readonly Guid AdviceId = Guid.NewGuid();

    [Theory]
    [InlineData(PushPlanner.AdviceKid)]
    [InlineData(PushPlanner.AdviceCheer)]
    [InlineData(PushPlanner.AdviceReward)]
    public void AdviceForTheChildGoesOnlyToTheKid(string type)
    {
        var plan = PushPlanner.Plan(new[] { Advice(type) }, new[] { MamaR, KidR }, details: false);
        var push = Assert.Single(plan);
        Assert.Equal(RecipientKind.Device, push.Kind);
        Assert.Equal(AdviceId.ToString(), push.Data["advice_id"]);
        NoPrivateText(push);
    }

    [Theory]
    [InlineData(PushPlanner.AdviceParent, "Joso ima savjet za vas")]
    [InlineData(PushPlanner.AdviceTurnaround, "Preokret! Bolja ocjena nakon savjeta")]
    public void AdviceForTheParentHasNoNameSubjectOrGrade(string type, string title)
    {
        var plan = PushPlanner.Plan(new[] { Advice(type) }, new[] { MamaR, KidR }, details: true);
        var push = Assert.Single(plan);
        Assert.Equal(RecipientKind.Parent, push.Kind);
        Assert.Equal(title, push.Title);
        Assert.Equal(AdviceId.ToString(), push.Data["advice_id"]);
        NoPrivateText(push);
    }

    [Fact]
    public void CheerShowsWhoAndTheMessage()
    {
        var push = Assert.Single(PushPlanner.Plan(
            new[] { Advice(PushPlanner.AdviceCheer, " Vjerujem u tebe,\n možeš ti to! ", "mama") }, new[] { KidR }, false));
        Assert.Equal("Mama ti šalje poruku", push.Title);
        Assert.Equal("„Vjerujem u tebe, možeš ti to!”", push.Body);
        var nobody = Assert.Single(PushPlanner.Plan(new[] { Advice(PushPlanner.AdviceCheer) }, new[] { KidR }, false));
        Assert.Equal("Roditelj ti šalje poruku", nobody.Title);
    }

    // --- SQL shape (the same queries are checked by supabase/tests/17_push_sender.sql) ---

    [Fact]
    public void ClaimSqlLocksOnlyUnsentRowsOfTheLastDay()
    {
        var sql = PushRepository.ClaimSql;
        Assert.Contains("n.pushed_at is null", sql);
        Assert.Contains("coalesce(n.send_after, n.created_at) > now() - interval '24 hours'", sql);
        Assert.Contains("(n.send_after is null or n.send_after <= now())", sql);
        Assert.Contains("n.type = any($1)", sql);
        Assert.Contains("limit $2", sql);
        Assert.EndsWith("for update of n skip locked", sql);
        // nothing the service has no grant for (read_at, birth_year, display_name)
        Assert.DoesNotContain("read_at", sql);
        Assert.DoesNotContain("display_name", sql);
    }

    [Fact]
    public void RecipientsSqlUsesOnlyTheCurrentPhone()
    {
        Assert.Contains("d.revoked_at is null", PushRepository.RecipientsSql);
        Assert.Contains("p.family_id = any($1)", PushRepository.RecipientsSql);
        Assert.Contains("d.child_id = any($2)", PushRepository.RecipientsSql);
    }

    [Fact]
    public void ClearingOnlyTouchesTheRejectedToken()
    {
        Assert.Contains("where push_token = any($1)", PushRepository.ClearParentTokensSql);
        Assert.Contains("where push_token = any($1)", PushRepository.ClearDeviceTokensSql);
    }

    // --- FCM ---

    [Fact]
    public void MessageCarriesTokenTextAndData()
    {
        var p = PushPlanner.Plan(new[] { Grade() }, new[] { KidR }, details: false).Single();
        var m = FcmPushSender.ToMessage(p);
        Assert.Equal("kid-fid", m.Token);
        Assert.Equal("Nova ocjena", m.Notification.Title);
        Assert.Equal(PushPlanner.NewGrade, m.Data["type"]);
    }

    [Fact]
    public void SenderIsOffWithoutCredentials()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.False(new FcmPushSender(config, NullLogger<FcmPushSender>.Instance).IsConfigured);
    }

    // --- worker round ---

    private sealed class FakeClaim : IPushClaim
    {
        public IReadOnlyList<PendingPush> Rows { get; init; } = Array.Empty<PendingPush>();
        public IReadOnlyList<PushRecipient> Recipients { get; init; } = Array.Empty<PushRecipient>();
        public List<Guid>? Pushed;
        public List<string>? Dead;
        public bool Disposed;

        public Task CompleteAsync(IReadOnlyCollection<Guid> pushed, IReadOnlyCollection<string> deadTokens, CancellationToken ct)
        {
            Pushed = pushed.ToList();
            Dead = deadTokens.ToList();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeRepo : IPushRepository
    {
        public FakeClaim Claim = new();
        public bool IsConfigured => true;

        public Task<IPushClaim> ClaimAsync(IReadOnlyCollection<string> types, int limit, CancellationToken ct) =>
            Task.FromResult<IPushClaim>(Claim);
    }

    private sealed class FakeSender : IPushSender
    {
        public Func<OutgoingPush, SendStatus> Status = _ => SendStatus.Sent;
        public bool Throw;
        public List<OutgoingPush> Sent = new();
        public bool IsConfigured => true;

        public Task<IReadOnlyList<SendResult>> SendAsync(IReadOnlyList<OutgoingPush> pushes, CancellationToken ct)
        {
            if (Throw)
                throw new HttpRequestException("offline");
            Sent.AddRange(pushes);
            return Task.FromResult<IReadOnlyList<SendResult>>(pushes.Select(p => new SendResult(p.Token, Status(p))).ToList());
        }
    }

    private static PushWorker Worker(FakeRepo repo, FakeSender sender) =>
        new(repo, sender, new ConfigurationBuilder().AddInMemoryCollection().Build(), NullLogger<PushWorker>.Instance);

    [Fact]
    public async Task RoundSendsStampsAndClearsDeadTokens()
    {
        var row = Grade(value: 2);
        var repo = new FakeRepo { Claim = new FakeClaim { Rows = new[] { row }, Recipients = new[] { MamaR, KidR } } };
        var sender = new FakeSender { Status = p => p.Token == "kid-fid" ? SendStatus.DeadToken : SendStatus.Sent };

        Assert.Equal(1, await Worker(repo, sender).RunOnceAsync(CancellationToken.None));
        Assert.Equal(2, sender.Sent.Count);
        Assert.Equal(new[] { row.Id }, repo.Claim.Pushed);
        Assert.Equal(new[] { "kid-fid" }, repo.Claim.Dead);
        Assert.True(repo.Claim.Disposed);
    }

    [Fact]
    public async Task RowWithoutRecipientsIsStillStamped()
    {
        var row = Grade();
        var repo = new FakeRepo { Claim = new FakeClaim { Rows = new[] { row } } };
        var sender = new FakeSender();
        await Worker(repo, sender).RunOnceAsync(CancellationToken.None);
        Assert.Empty(sender.Sent);
        Assert.Equal(new[] { row.Id }, repo.Claim.Pushed);
    }

    [Fact]
    public async Task FcmFailureLeavesRowsForTheNextRound()
    {
        var repo = new FakeRepo { Claim = new FakeClaim { Rows = new[] { Grade(value: 2) }, Recipients = new[] { MamaR } } };
        var sender = new FakeSender { Throw = true };
        await Assert.ThrowsAsync<HttpRequestException>(() => Worker(repo, sender).RunOnceAsync(CancellationToken.None));
        Assert.Null(repo.Claim.Pushed); // not completed: rolled back on dispose
        Assert.True(repo.Claim.Disposed);
    }
}
