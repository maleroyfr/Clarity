using Clarity.Core;
using Shouldly;

namespace Clarity.Core.Tests;

public sealed class SsoDecisionBasisTests
{
    [Fact]
    public void LegacyBasesRequireAnExplicitNewRevision()
    {
        var current = Basis(new BasisValue("appId", "\"synthetic\"", false));
        var legacy = DecisionBasis.Serialize(InventoryPresence.Observed, [new BasisValue("appId", "\"synthetic\"", false)]);
        SsoDecisionBasis.Changes(null, current).ShouldBe([new(SsoDecisionBasis.BasisToComplete, null, "2")]);
        SsoDecisionBasis.Changes(legacy, current).ShouldBe([new(SsoDecisionBasis.BasisToComplete, null, "2")]);
    }

    [Fact]
    public void OnlyKnownMaterialEvidenceCreatesAChange()
    {
        var recorded = Basis(new BasisValue("appId", "\"synthetic\"", false), new BasisValue("webRedirectUriHashes", "[\"a\",\"b\"]", false));
        SsoDecisionBasis.Changes(recorded, Basis(new BasisValue("webRedirectUriHashes", "[\"a\",\"b\"]", false),
            new BasisValue("appId", "\"synthetic\"", false))).ShouldBeEmpty();
        SsoDecisionBasis.RequiresReview(recorded, Basis([])).ShouldBeFalse();
        SsoDecisionBasis.Changes(recorded, Basis(new BasisValue("appId", "\"synthetic\"", false))).ShouldBeEmpty();
        SsoDecisionBasis.Changes(recorded, Basis(new BasisValue("webRedirectUriHashes", "null", false))).ShouldBeEmpty();
        SsoDecisionBasis.Changes(recorded, Basis(new BasisValue("webRedirectUriHashes", "[\"different\"]", true))).ShouldBeEmpty();
        SsoDecisionBasis.Changes(recorded, Basis(new BasisValue("webRedirectUriHashes", "[\"a\",\"c\"]", false)))
            .ShouldBe([new BasisChange("webRedirectUriHashes", "[\"a\",\"b\"]", "[\"a\",\"c\"]")]);
        SsoDecisionBasis.RequiresReview(recorded, Basis(new BasisValue("webRedirectUriHashes", "[\"a\",\"c\"]", false))).ShouldBeTrue();
        SsoDecisionBasis.Changes(Basis(new BasisValue("relationship:appRoleAssignmentResource", "[\"role\"]", false)),
            Basis(new BasisValue("relationship:appRoleAssignmentResource", "[]", false)))
            .ShouldBe([new BasisChange("relationship:appRoleAssignmentResource", "[\"role\"]", "[]")]);
        var flagged = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new BasisChange("webRedirectUriHashes", "[\"a\",\"b\"]", "[\"a\",\"c\"]")
        });
        SsoDecisionBasis.CanClearReview(flagged, recorded, Basis([])).ShouldBeFalse();
        SsoDecisionBasis.CanClearReview(flagged, recorded, Basis(new BasisValue("webRedirectUriHashes", "[\"a\",\"b\"]", false)))
            .ShouldBeTrue();
        SsoDecisionBasis.Changes(recorded, Basis(new BasisValue("requestedPermissions", "[\"role\"]", false)))
            .ShouldBe([new BasisChange(SsoDecisionBasis.BasisToComplete, null, "requestedPermissions")]);
    }

    [Fact]
    public void UnprovenAbsenceDoesNotBecomeADeletion()
    {
        var recorded = Basis(Array.Empty<BasisValue>());
        var absent = SsoDecisionBasis.Serialize(InventoryPresence.AbsentFromScope, []);
        var deleted = SsoDecisionBasis.Serialize(InventoryPresence.Deleted, []);
        SsoDecisionBasis.Changes(recorded, absent).ShouldBeEmpty();
        SsoDecisionBasis.Changes(recorded, deleted)
            .ShouldBe([new BasisChange(DecisionBasis.PresenceField, "Observed", "Deleted")]);
    }

    private static string Basis(params BasisValue[] values) => SsoDecisionBasis.Serialize(InventoryPresence.Observed, values);
}
