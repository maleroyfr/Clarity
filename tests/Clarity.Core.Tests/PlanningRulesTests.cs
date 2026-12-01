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
