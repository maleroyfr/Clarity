using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;

namespace Clarity.Web.Services;

public static class DevelopmentDemoData
{
    public const string Marker = "Clarity synthetic scenarios v2";
    public const int PersonLimit = 50;
    public static IReadOnlyList<string> Clients { get; } =
        ["Contoso", "Relecloud", "Adventure Works", "Fabrikam"];
    public static ProjectScenario Scenario(int client) => (ProjectScenario)client;
    public static string ProjectName(int client) => Scenario(client) switch
    {
        ProjectScenario.TenantToTenant => "Migration Microsoft 365",
        ProjectScenario.CarveOut => "Séparation d’activité",
        ProjectScenario.CarveIn => "Intégration d’activité",
        ProjectScenario.AuditOnly => "Audit des environnements",
        _ => throw new ArgumentOutOfRangeException(nameof(client))
    };
    public static Guid Id(string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{Marker}:{key}")).AsSpan(0, 16));
    public static string Person(int client, int index) => Id($"person:{client}:{index}").ToString();
    public static string Domain(int client) => Clients[client].ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal) + ".example.test";
    public static string DisplayName(int client, int person) => $"{new[] { "Alex", "Camille", "Morgan", "Sam" }[person]} {Clients[client]}";
    public static DateTimeOffset Observed { get; } = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<DiscoveryPackage> Packages(int client, ProjectEnvironment environment, DiscoveryCatalog catalog)
    {
        var ad = environment.Kind == EnvironmentKind.AdForest;
        var hasUsers = client != 2 || environment.Role != EnvironmentRole.Target;
        var scope = new CollectionScope(ad ? "domain" : "tenant", ad ? Domain(client) : environment.ExternalId);
        var objects = new List<ObjectRecord>();
        var relations = new List<RelationshipRecord>();
        var sections = new List<(string Id, CoverageStatus Status)>();
        var ns = ad ? "ad.objectGUID" : "microsoft.graph";
        ExternalReference User(int index) => new("user", ns, Person(client, index));
        ExternalReference Group() => new("group", ns, Id($"group:{client}").ToString());
        void Add(string section, string type, string key, params (string Name, object? Value)[] attributes) =>
            objects.Add(new(section, type, type is "site" or "oneDrive" ? "sharepoint.siteId" : type == "groupPolicyObject" ? "ad.gpoId" : ns, key, Observed,
                attributes.ToDictionary(x => x.Name, x => JsonSerializer.SerializeToElement(x.Value))));
        void Relation(string section, string type, ExternalReference from, ExternalReference to) =>
            relations.Add(new(section, type, from, to, Observed));

        var userSection = ad ? "ad.users" : "entra.users";
        sections.Add((userSection, client == 1 ? CoverageStatus.Partial : CoverageStatus.Complete));
        if (hasUsers)
        {
            for (var person = 0; person < 4; person++)
            {
                var mail = $"person{person + 1}@{Domain(client)}";
                var attributes = new List<(string, object?)>
                {
                    ("displayName", DisplayName(client, person)), ("userPrincipalName", mail),
                    ("mail", person == 3 ? null : mail), (ad ? "enabled" : "accountEnabled", person != 2)
                };
                if (ad)
                {
                    attributes.Add(("sAMAccountName", $"person{person + 1}"));
                    attributes.Add(("distinguishedName", $"CN=person{person + 1},OU={(person < 2 ? "Sales" : "Finance")},DC=demo,DC=test"));
                }
                else { attributes.Add(("userType", person == 3 ? "Guest" : "Member")); }
                Add(userSection, "user", Person(client, person), [.. attributes]);
            }
        }
        var groupSection = ad ? "ad.groups" : "entra.groups";
        sections.Add((groupSection, CoverageStatus.Complete));
        Add(groupSection, "group", Group().ExternalId, ("displayName", $"{Clients[client]} Finance"),
            ("mail", $"pilot@{Domain(client)}"));
        if (hasUsers)
        {
            for (var person = 0; person < 3; person++) { Relation(groupSection, "memberOf", User(person), Group()); }
        }
        if (ad)
        {
            sections.Add(("ad.computers", CoverageStatus.Complete));
            Add("ad.computers", "computer", Id($"device:{client}").ToString(),
                ("displayName", $"PC-{client + 1:00}"), ("enabled", true), ("operatingSystem", "Windows 11"));
            sections.Add(("ad.ous", CoverageStatus.Complete));
            Add("ad.ous", "organizationalUnit", Id($"ou:{client}").ToString(),
                ("displayName", "Sales"), ("distinguishedName", "OU=Sales,DC=demo,DC=test"));
            sections.Add(("officeGpo.policies", CoverageStatus.Partial));
            Add("officeGpo.policies", "groupPolicyObject", Id($"gpo:{client}").ToString(), ("displayName", "Configuration Office"), ("gpoStatus", "AllSettingsEnabled"));
            sections.Add(("officeGpo.links", CoverageStatus.Failed));
        }
        else
        {
            sections.Add(("entra.devices", CoverageStatus.Complete));
            Add("entra.devices", "device", Id($"device:{client}").ToString(), ("displayName", $"PC-{client + 1:00}"), ("operatingSystem", "Windows 11"), ("accountEnabled", true));
            sections.Add(("entra.domains", CoverageStatus.Complete));
            Add("entra.domains", "domain", Domain(client), ("isDefault", true), ("isVerified", true), ("authenticationType", "Managed"));
            sections.Add(("entra.licenses", CoverageStatus.Complete));
            Add("entra.licenses", "subscribedSku", Id($"sku:{client}").ToString(), ("skuPartNumber", "SPE_E3"), ("consumedUnits", 3), ("enabledUnits", 4));
            sections.Add(("exchange.mailboxes", CoverageStatus.Complete));
            if (hasUsers)
            {
                for (var person = 0; person < 3; person++)
                {
                    var mailbox = new ExternalReference("mailbox", ns, Id($"mailbox:{client}:{person}").ToString());
                    Add("exchange.mailboxes", "mailbox", mailbox.ExternalId, ("displayName", DisplayName(client, person)),
                        ("mail", $"person{person + 1}@{Domain(client)}"), ("recipientTypeDetails", person == 2 ? "SharedMailbox" : "UserMailbox"));
                    Relation("exchange.mailboxes", "mailboxOf", mailbox, User(person));
                }
            }
            sections.Add(("exchange.mailboxStatistics", CoverageStatus.Failed));
            sections.Add(("teams.teams", CoverageStatus.Complete));
            var team = new ExternalReference("team", ns, Group().ExternalId);
            Add("teams.teams", "team", team.ExternalId, ("displayName", "Projet Atlas"), ("visibility", "Private"));
            Relation("teams.teams", "teamGroup", team, Group());
            sections.Add(("teams.channels", CoverageStatus.Complete));
            var channel = new ExternalReference("teamChannel", ns, Id($"channel:{client}").ToString());
            Add("teams.channels", channel.Type, channel.ExternalId, ("displayName", "General"), ("membershipType", "standard"));
            Relation("teams.channels", "channelInTeam", channel, team);
            sections.Add(("sharepoint.sites", CoverageStatus.Complete));
            Add("sharepoint.sites", "site", Id($"site:{client}").ToString(), ("displayName", "Documents Finance"),
                ("webUrl", $"https://{Domain(client)}/sites/pilot"));
            sections.Add(("onedrive.accounts", CoverageStatus.Partial));
            if (hasUsers)
            {
                Add("onedrive.accounts", "oneDrive", Id($"drive:{client}").ToString(), ("driveType", "business"),
                    ("siteUrl", $"https://{Domain(client)}/personal/person1"),
                    ("quotaUsedBytes", 2147483648L), ("quotaTotalBytes", 1099511627776L));
                Relation("onedrive.accounts", "ownerOf", User(0), new("oneDrive", "sharepoint.siteId", Id($"drive:{client}").ToString()));
            }
            sections.Add(("intune.managedDevices", CoverageStatus.Complete));
            Add("intune.managedDevices", "managedDevice", Id($"managed:{client}").ToString(), ("deviceName", $"PC-{client + 1:00}"),
                ("operatingSystem", "Windows"), ("complianceState", client % 2 == 0 ? "compliant" : "noncompliant"));
            sections.Add(("applicationsSso.applications", CoverageStatus.Complete));
            Add("applicationsSso.applications", "application", Id($"application:{client}").ToString(),
                ("displayName", "Portail RH"), ("appId", Id($"appId:{client}").ToString()), ("signInAudience", "AzureADMyOrg"));
            sections.Add(("applicationsSso.servicePrincipals", CoverageStatus.Failed));
            sections.Add(("powerbi.workspaces", CoverageStatus.Partial));
            Add("powerbi.workspaces", "powerBIWorkspace", Id($"bi:{client}").ToString(), ("displayName", "Reporting Finance"));
        }

        // Each package keeps the real catalog shape but explicitly identifies a simulated observation.
        return sections.GroupBy(s => catalog.Sections[s.Id].ProducerIds[0]).Select(group =>
        {
            var producer = catalog.Producers[group.Key];
            var ids = group.Select(s => s.Id).ToArray();
            var packageObjects = objects.Where(o => ids.Contains(o.SectionId)).ToArray();
            var packageRelations = relations.Where(r => ids.Contains(r.SectionId)).ToArray();
            var results = group.Select(s => new SectionResult(s.Id, s.Id, s.Status, scope,
                packageObjects.Where(o => o.SectionId == s.Id).SelectMany(o => o.Attributes.Keys).Distinct().ToArray(),
                packageRelations.Where(r => r.SectionId == s.Id).Select(r => r.RelationType).Distinct().ToArray(),
                s.Status == CoverageStatus.Failed ? null : packageObjects.Count(o => o.SectionId == s.Id),
                s.Status == CoverageStatus.Failed ? null : packageRelations.Count(r => r.SectionId == s.Id),
                s.Status == CoverageStatus.Partial ? [new("SyntheticPartial", "Démonstration simulée : couverture partielle, aucune collecte réelle.")] : [],
                s.Status == CoverageStatus.Failed ? [new("SyntheticPrerequisite", "Démonstration simulée : prérequis manquant, aucune collecte réelle.")] : [])).ToArray();
            var package = new DiscoveryPackage(new("1.0", Id($"run:{environment.Id}:{group.Key}"), group.Key, producer.Version,
                environment.Kind.ToString(), environment.ExternalId, scope, Observed, Observed, new Dictionary<string, string>(), Marker),
                packageObjects, packageRelations, results);
            catalog.ValidatePackage(package);
            new PackageValidator().Validate(package);
            return package;
        }).ToArray();
    }
}
