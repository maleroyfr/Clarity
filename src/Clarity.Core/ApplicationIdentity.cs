namespace Clarity.Core;

public enum ApplicationIdentityKind { Registration, LocalPrincipal, ExternalPrincipal, ManagedIdentity, LegacyPrincipal, Unknown }

public static class ApplicationIdentity
{
    public static ApplicationIdentityKind Classify(string objectType, string? principalType, Guid? ownerTenant, Guid? environmentTenant) =>
        objectType switch
        {
            "application" => ApplicationIdentityKind.Registration,
            "servicePrincipal" when principalType == "ManagedIdentity" => ApplicationIdentityKind.ManagedIdentity,
            "servicePrincipal" when principalType == "Legacy" => ApplicationIdentityKind.LegacyPrincipal,
            "servicePrincipal" when principalType == "Application" && ownerTenant.HasValue && environmentTenant.HasValue =>
                ownerTenant == environmentTenant ? ApplicationIdentityKind.LocalPrincipal : ApplicationIdentityKind.ExternalPrincipal,
            _ => ApplicationIdentityKind.Unknown
        };
}
