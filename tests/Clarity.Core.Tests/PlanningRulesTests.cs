using Shouldly;

namespace Clarity.Core.Tests;

public class PlanningRulesTests
{
    private static readonly DateOnly Start = new(2026, 3, 2);

    [Fact]
    public void NormalizeTrimsTextDropsMilestoneEndAndKeepsOnlyWaveLabels()
    {
        var milestone = PlanningRules.Normalize(new(PlanItemKind.Milestone, "  Go live ", Start, Start.AddDays(3), "Vague 1", null));
        (milestone.Name, milestone.EndDate, milestone.WaveLabel, milestone.Notes).ShouldBe(("Go live", (DateOnly?)null, (string?)null, ""));

        var wave = PlanningRules.Normalize(new(PlanItemKind.Wave, "Pilote", Start, Start.AddDays(7), " Vague 1 ", " note "));
        (wave.WaveLabel, wave.Notes).ShouldBe(("Vague 1", "note"));
    }

    [Theory]
    [InlineData(PlanItemKind.Phase, "Cadrage", null, null)]
    [InlineData(PlanItemKind.Phase, "Cadrage", -1, null)]
    [InlineData(PlanItemKind.Wave, "Pilote", 5, null)]
    [InlineData(PlanItemKind.Wave, "Pilote", 5, "  ")]
    [InlineData(PlanItemKind.Milestone, " ", null, null)]
    public void NormalizeRejectsMissingEndsLabelsAndNames(PlanItemKind kind, string name, int? endOffset, string? wave)
    {
        DateOnly? end = endOffset is { } days ? Start.AddDays(days) : null;
        Should.Throw<ArgumentException>(() => PlanningRules.Normalize(new(kind, name, Start, end, wave, null)));
    }

    [Fact]
    public void NormalizeRejectsOutOfRangeDatesAndLongNotes()
    {
        Should.Throw<ArgumentException>(() => PlanningRules.Normalize(new(PlanItemKind.Milestone, "Old", new(1999, 12, 31), null, null, null)));
        Should.Throw<ArgumentException>(() => PlanningRules.Normalize(new(PlanItemKind.Milestone, "Notes", Start, null, null,
            new string('x', PlanningRules.MaxNotes + 1))));
    }

    [Fact]
    public void CycleDetectionFollowsTransitiveEdgesAndRejectsSelfEdges()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        (Guid, Guid)[] edges = [(a, b), (b, c)];
        PlanningRules.CreatesCycle(edges, c, a).ShouldBeTrue();
        PlanningRules.CreatesCycle(edges, a, a).ShouldBeTrue();
        PlanningRules.CreatesCycle(edges, a, c).ShouldBeFalse();
    }

    [Fact]
    public void EarlyStartsAreSuccessorsBeginningBeforeTheirPredecessorEnds()
    {
        var phase = Item(PlanItemKind.Phase, "Cadrage", Start, Start.AddDays(10));
        var early = Item(PlanItemKind.Wave, "Pilote", Start.AddDays(5), Start.AddDays(12));
        var onTime = Item(PlanItemKind.Milestone, "Go", Start.AddDays(10), null);
        var result = PlanningRules.EarlyStarts([phase, early, onTime],
            [Edge(phase, early), Edge(phase, onTime)]);
        result.ShouldBe([early.Id]);
    }

    [Fact]
    public void SnapshotReportsElementsInProgressAndTheNextStart()
    {
        var done = Item(PlanItemKind.Phase, "Cadrage", Start, Start.AddDays(4));
        var running = Item(PlanItemKind.Wave, "Pilote", Start.AddDays(3), Start.AddDays(9));
        var milestone = Item(PlanItemKind.Milestone, "Go", Start.AddDays(6), null);
        var later = Item(PlanItemKind.Wave, "Vague 2", Start.AddDays(20), Start.AddDays(30));
        var snapshot = PlanningRules.Snapshot([later, milestone, running, done], Start.AddDays(6));
        snapshot.Current.ShouldBe([running, milestone]);
        snapshot.Next.ShouldBe(later);
        snapshot.Total.ShouldBe(4);
    }

    [Fact]
    public void TasksBelongToAGroupAndLastOneDayWithoutAnEnd()
    {
        var phase = Guid.NewGuid();
        var task = PlanningRules.Normalize(new(PlanItemKind.Task, " Bascule ", Start, null, "Vague 1", null, phase, "  Equipe  A ",
            PlanStatus.InProgress, 90));
        task.ShouldBe(new(PlanItemKind.Task, "Bascule", Start, Start, null, "", phase, "Equipe A", PlanStatus.InProgress, 90));
        PlanningRules.Normalize(new(PlanItemKind.Task, "Runbook", null, null, null, null, phase)).EndDate.ShouldBeNull();
        PlanningRules.Normalize(new(PlanItemKind.Phase, "Cadrage", null, null, null, null, phase)).ParentId.ShouldBeNull();
        Should.Throw<ArgumentException>(() => PlanningRules.Normalize(new(PlanItemKind.Task, "Orpheline", Start, null, null, null)));
        Should.Throw<ArgumentException>(() => PlanningRules.Normalize(new(PlanItemKind.Task, "Fin seule", null, Start, null, null, phase)));
        Should.Throw<ArgumentException>(() => PlanningRules.Normalize(new(PlanItemKind.Task, "Longue", null, null, null, null, phase,
            EffortMinutes: PlanningRules.MaxEffortMinutes + 1)));
    }

    [Theory]
    [InlineData("0:05", 5)]
    [InlineData("4:00", 240)]
    [InlineData("1h30", 90)]
    [InlineData("2 h", 120)]
    [InlineData("45 min", 45)]
    [InlineData("75", 75)]
    public void EffortsReadRunbookNotations(string text, int minutes)
    {
        PlanningRules.TryParseEffort(text, out var parsed).ShouldBeTrue();
        parsed.ShouldBe(minutes);
        PlanningRules.TryParseEffort(PlanningRules.FormatEffort(parsed), out var roundTrip).ShouldBeTrue();
        roundTrip.ShouldBe(minutes);
    }

    [Theory]
    [InlineData("1:75")]
    [InlineData("demain")]
    [InlineData("-5")]
    public void EffortsRejectUnreadableText(string text) => PlanningRules.TryParseEffort(text, out _).ShouldBeFalse();

    [Fact]
    public void CalendarListsWorkingDaysUnderIsoWeeksAndLocatesPeriods()
    {
        var french = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
        var days = PlanCalendar.Columns(new(2026, 4, 15), new(2026, 4, 21), PlanScale.Day, french)!;
        days.Select(d => d.Label).ShouldBe(["L", "M", "M", "J", "V", "L", "M"]);
        days.Select(d => d.Group).Distinct().ShouldBe(["S16", "S17"]);
        PlanCalendar.Locate(days, new(2026, 4, 18), new(2026, 4, 19)).ShouldBe((5, 5));
        PlanCalendar.Locate(days, new(2026, 4, 14), new(2026, 4, 20)).ShouldBe((1, 5));

        var weeks = PlanCalendar.Columns(new(2026, 4, 15), new(2026, 6, 30), PlanScale.Week, french)!;
        (weeks[0].Label, weeks[0].Start, weeks[^1].Label).ShouldBe(("S16", new DateOnly(2026, 4, 13), "S27"));
        PlanCalendar.Columns(new(2026, 1, 1), new(2028, 1, 1), PlanScale.Day, french).ShouldBeNull();
    }

    [Fact]
    public void FitScaleUsesAvailableTimelineWidthAndFallsBackForLongRanges()
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
        var from = new DateOnly(2026, 3, 2);
        var to = from.AddDays(4);
        PlanCalendar.FitScale(from, to, 240, culture).ShouldBe(PlanScale.Day);
        PlanCalendar.FitScale(from, to, 239, culture).ShouldBe(PlanScale.Week);
        PlanCalendar.FitScale(from, from.AddYears(2), 500, culture).ShouldBe(PlanScale.Month);
        PlanCalendar.Columns(from, from.AddYears(40), PlanScale.Month, culture).ShouldBeNull();
    }

    [Fact]
    public void OutlineListsGroupsByDateEachFollowedByItsTasks()
    {
        var late = Item(PlanItemKind.Phase, "Bascule", Start.AddDays(10), Start.AddDays(12));
        var early = Item(PlanItemKind.Phase, "Cadrage", Start, Start.AddDays(4));
        var second = Item(PlanItemKind.Task, "Atelier", Start.AddDays(1), null);
        var first = Item(PlanItemKind.Task, "Kickoff", Start.AddDays(2), null);
        second.ParentId = first.ParentId = early.Id;
        (first.Position, second.Position) = (0, 1);
        PlanningRules.Outline([second, late, first, early]).ShouldBe([early, first, second, late]);
        var undated = Item(PlanItemKind.Phase, "Vide", Start, null);
        undated.StartDate = null;
        PlanningRules.Span(undated, [first, second]).ShouldBe((Start.AddDays(1), Start.AddDays(2)));
    }
    [Fact]
    public void ModelValidationRejectsUnnormalizedItemsAndSelfDependencies()
    {
        var item = Item(PlanItemKind.Phase, "Cadrage", Start, Start.AddDays(1));
        ModelRules.Validate(item);
        item.Name = " Cadrage";
        Should.Throw<ArgumentException>(() => ModelRules.Validate(item));
        var self = Guid.NewGuid();
        Should.Throw<ArgumentException>(() => ModelRules.Validate(new PlanDependency
        {
            WorkspaceId = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            PredecessorId = self,
            SuccessorId = self
        }));
    }

    private static PlanItem Item(PlanItemKind kind, string name, DateOnly start, DateOnly? end) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = Guid.NewGuid(),
        ProjectId = Guid.NewGuid(),
        Kind = kind,
        Name = name,
        StartDate = start,
        EndDate = end,
        WaveLabel = kind == PlanItemKind.Wave ? name : null,
        Revision = 1,
        OperationId = Guid.NewGuid()
    };

    private static PlanDependency Edge(PlanItem before, PlanItem after) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = before.WorkspaceId,
        ProjectId = before.ProjectId,
        PredecessorId = before.Id,
        SuccessorId = after.Id
    };
}
