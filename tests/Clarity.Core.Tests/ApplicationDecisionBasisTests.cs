using System.Text.Json;
using Clarity.Core;
using Shouldly;

namespace Clarity.Core.Tests;

public sealed class ApplicationDecisionBasisTests
{
    [Fact]
    public void ComparesOnlyRelevantEvidenceAndConsultantAssumptions()
    {
        var source = Basis("appId", "\"synthetic\"");
        var linked = Guid.NewGuid();
        var target = Guid.NewGuid();
        var mapping = new ApplicationMappingBasis(Guid.NewGuid(), target, MappingState.Validated);
        var snapshot = new ApplicationDecisionSnapshot(source, new Dictionary<Guid, string> { [linked] = source },
            new(ScopeValue.Include, "Wave 1", null), [mapping], new Dictionary<Guid, string> { [target] = source }, null, null);
        var recorded = ApplicationDecisionBasis.Serialize(snapshot);

        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(snapshot)).ShouldBeEmpty();
        var changed = snapshot with { Linked = new Dictionary<Guid, string> { [linked] = Basis("appId", "\"changed\"") } };
        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(changed))
            .ShouldContain(x => x.Field == $"linked:{linked}:appId");
        changed = snapshot with { Scope = new(ScopeValue.Exclude, "Wave 1", null) };
        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(changed)).ShouldContain(x => x.Field == "scope");
        changed = snapshot with { Mappings = [mapping with { State = MappingState.ToReview }] };
        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(changed)).ShouldContain(x => x.Field == "mapping");
        changed = snapshot with { Targets = new Dictionary<Guid, string> { [target] = Basis("appId", "\"changed\"") } };
        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(changed))
            .ShouldContain(x => x.Field == $"target:{target}:appId");
    }

    [Fact]
    public void IncompleteEvidenceCannotProveAConfigurationChange()
    {
        var source = Basis("appId", "\"synthetic\"");
        var snapshot = new ApplicationDecisionSnapshot(source, new Dictionary<Guid, string>(), null, [], new Dictionary<Guid, string>(), null, null);
        var recorded = ApplicationDecisionBasis.Serialize(snapshot);
        var partial = snapshot with { Source = SsoDecisionBasis.Serialize(InventoryPresence.Observed, []) };
        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(partial)).ShouldBeEmpty();
        ApplicationDecisionBasis.Changes(null, recorded).ShouldContain(x => x.Field == ApplicationDecisionBasis.BasisToComplete);
        var newEvidence = snapshot with
        {
            Source = SsoDecisionBasis.Serialize(InventoryPresence.Observed,
            [new("appId", "\"synthetic\"", false), new("signInAudience", "\"synthetic\"", false)])
        };
        ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(newEvidence))
            .ShouldContain(x => x.Field == ApplicationDecisionBasis.BasisToComplete);
        var changed = snapshot with { Source = Basis("appId", "\"different\"") };
        var flag = JsonSerializer.Serialize(ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(changed)));
        ApplicationDecisionBasis.CanClearReview(flag, recorded, ApplicationDecisionBasis.Serialize(partial)).ShouldBeFalse();
        ApplicationDecisionBasis.CanClearReview(flag, recorded, recorded).ShouldBeTrue();
    }

    [Fact]
    public void RevertedChangesClearIndependentlyAndIncompleteEvidenceRetainsItsReview()
    {
        var source = Basis("appId", "\"original\"");
        var snapshot = new ApplicationDecisionSnapshot(source, new Dictionary<Guid, string>(),
            new(ScopeValue.Include, "Wave 1", null), [], new Dictionary<Guid, string>(), null, null);
        var recorded = ApplicationDecisionBasis.Serialize(snapshot);
        var changed = snapshot with { Source = Basis("appId", "\"changed\""), Scope = new(ScopeValue.Exclude, "Wave 1", null) };
        var flagged = JsonSerializer.Serialize(ApplicationDecisionBasis.Changes(recorded, ApplicationDecisionBasis.Serialize(changed)));

        var scopeOnly = ApplicationDecisionBasis.Serialize(snapshot with { Scope = changed.Scope });
        ApplicationDecisionBasis.PendingChanges(recorded, scopeOnly, flagged).Select(c => c.Field).ShouldBe(["scope"]);
        var incomplete = ApplicationDecisionBasis.Serialize(changed with { Source = SsoDecisionBasis.Serialize(InventoryPresence.Observed, []) });
        ApplicationDecisionBasis.PendingChanges(recorded, incomplete, flagged).Select(c => c.Field)
            .ShouldContain("source:appId");
        var changedAgain = ApplicationDecisionBasis.Serialize(changed with { Source = Basis("appId", "\"another\"") });
        ApplicationDecisionBasis.PendingChanges(recorded, changedAgain, flagged).Count(c => c.Field == "source:appId").ShouldBe(1);
    }

    [Fact]
    public void AssignedPopulationScopeChangesAreReviewableWithoutTreatingMissingEvidenceAsReversion()
    {
        var person = Guid.NewGuid();
        var source = Basis("appId", "\"synthetic\"");
        var snapshot = new ApplicationDecisionSnapshot(source, new Dictionary<Guid, string>(), null, [],
            new Dictionary<Guid, string>(), null, null, new Dictionary<Guid, ApplicationScopeBasis?> { [person] = null });
        var recorded = ApplicationDecisionBasis.Serialize(snapshot);
        var changed = snapshot with
        {
            AssignedScope = new Dictionary<Guid, ApplicationScopeBasis?>
            { [person] = new(ScopeValue.Include, "Wave 1", null) }
        };
        var updated = ApplicationDecisionBasis.Serialize(changed);
        var changes = ApplicationDecisionBasis.Changes(recorded, updated);
        changes.ShouldContain(c => c.Field == $"assignedScope:{person}");
        var flag = JsonSerializer.Serialize(changes);
        var unavailable = ApplicationDecisionBasis.Serialize(snapshot with { AssignedScope = null });
        ApplicationDecisionBasis.PendingChanges(recorded, unavailable, flag).ShouldContain(c => c.Field == $"assignedScope:{person}");
        ApplicationDecisionBasis.PendingChanges(recorded, recorded, flag).ShouldBeEmpty();
    }

    [Fact]
    public void ReviewTextDescribesScopeAndRedactedConfigurationWithoutRawRecordJson()
    {
        var text = new TestText();
        var change = new BasisChange("assignedScope:" + Guid.NewGuid(), "null",
            JsonSerializer.Serialize(new ApplicationScopeBasis(ScopeValue.Include, "Wave 1", null)));
        ApplicationReviewText.Field(change, text).ShouldStartWith("ApplicationReview_AssignedScope");
        ApplicationReviewText.Value(change, change.Before, text).ShouldBe("Export_Undecided");
        ApplicationReviewText.Value(change, change.After, text).ShouldBe("ScopeDecision_Include · Wave 1");
        var configuration = new BasisChange("source:webRedirectUriHashes", "[\"synthetic-hash\"]", "[\"other-hash\"]");
        ApplicationReviewText.Field(configuration, text).ShouldBe("ApplicationReview_Source · webRedirectUriHashes");
        ApplicationReviewText.Value(configuration, configuration.Before, text).ShouldBe("synthetic-hash");
    }

    private sealed class TestText : IExportText
    {
        public string this[string key] => key;
    }

    private static string Basis(string field, string value) =>
        SsoDecisionBasis.Serialize(InventoryPresence.Observed, [new(field, value, false)]);
}
