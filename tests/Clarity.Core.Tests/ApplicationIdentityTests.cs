using Clarity.Core;
using Shouldly;

namespace Clarity.Core.Tests;

public sealed class ApplicationIdentityTests
{
    [Fact]
    public void IdentityClassificationRequiresEvidenceAndKeepsManagedAndLegacyPathsSeparate()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        ApplicationIdentity.Classify("application", null, null, null).ShouldBe(ApplicationIdentityKind.Registration);
        ApplicationIdentity.Classify("servicePrincipal", "Application", tenant, tenant).ShouldBe(ApplicationIdentityKind.LocalPrincipal);
        ApplicationIdentity.Classify("servicePrincipal", "Application", other, tenant).ShouldBe(ApplicationIdentityKind.ExternalPrincipal);
        ApplicationIdentity.Classify("servicePrincipal", "ManagedIdentity", null, tenant).ShouldBe(ApplicationIdentityKind.ManagedIdentity);
        ApplicationIdentity.Classify("servicePrincipal", "Legacy", null, tenant).ShouldBe(ApplicationIdentityKind.LegacyPrincipal);
        ApplicationIdentity.Classify("servicePrincipal", "Application", null, tenant).ShouldBe(ApplicationIdentityKind.Unknown);
        ApplicationIdentity.Classify("servicePrincipal", null, tenant, tenant).ShouldBe(ApplicationIdentityKind.Unknown);
        ApplicationIdentity.Classify("servicePrincipal", "FutureType", tenant, tenant).ShouldBe(ApplicationIdentityKind.Unknown);
    }
}
