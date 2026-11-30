using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clarity.Contracts;

namespace Clarity.Infrastructure;

public sealed class ApplicationsSsoCollector(DiscoveryCatalog catalog)
{
    public const string ProducerId = "clarity.graph.applicationsSso";
    private const string Assignments = "applicationsSso.appRoleAssignments";
    private const string ApplicationOwners = "applicationsSso.applicationOwners";
    private const string PrincipalOwners = "applicationsSso.servicePrincipalOwners";
    private const string DelegatedGrants = "applicationsSso.delegatedGrants";
    private const string Directory = "microsoft.graph";

    private static string ParentPath(CatalogSection section) => section.Endpoints[0]["GET ".Length..] + "?$select=id"
        + (section.Id switch
        {
            Assignments or ApplicationOwners or PrincipalOwners => "",
            "applicationsSso.applications" => ",displayName,appId,signInAudience,isFallbackPublicClient,identifierUris,web,spa,publicClient,appRoles,api,requiredResourceAccess",
            DelegatedGrants => ",clientId,resourceId,principalId,consentType,scope",
            _ => "," + string.Join(',', section.Attributes.Keys)
        });

    private static string ChildPath(CatalogSection section, string id) =>
        section.Endpoints[1]["GET ".Length..].Replace("{id}", GuidId(id), StringComparison.Ordinal)
        + (section.Id == Assignments ? "?$select=id," + string.Join(',', section.Attributes.Keys) : "?$select=id");

    private static bool IsChildSection(string capability) => capability is Assignments or ApplicationOwners or PrincipalOwners;

    internal static async Task<SectionAccess> ProbeAsync(GraphTransport graph, CatalogSection section, CancellationToken token)
    {
        using var page = await graph.GetAsync(ParentPath(section), token);
        var values = Values(page);
        if (IsChildSection(section.Id))
        {
            if (values.GetArrayLength() == 0)
            { return new(section.Id, false, section.Id == Assignments ? "SsoAssignmentsNotTested" : "SsoOwnersNotTested", section.Permissions); }
            using var child = await graph.GetAsync(ChildPath(section, RequiredString(values[0], "id")), token);
            Values(child);
        }
        return new(section.Id, true, "Available", section.Permissions);
    }

    public async Task<GraphSectionData> CollectAsync(GraphTransport graph, string capability, CollectionScope scope, CancellationToken token)
    {
        var section = catalog.Sections[capability];
        var sectionId = $"{capability}:{scope.Value}";
        var objects = new Dictionary<ExternalReference, ObjectRecord>();
        var edges = new Dictionary<(string, ExternalReference, ExternalReference), RelationshipRecord>();
        var parents = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<SectionIssue>();
        try
        {
            await graph.PagesAsync(ParentPath(section), async row =>
            {
                var id = RequiredString(row, "id");
                if (capability == DelegatedGrants)
                {
                    var fields = Fields(row);
                    var client = GuidField(row, "clientId");
                    var resource = GuidField(row, "resourceId");
                    fields["clientId"] = JsonSerializer.SerializeToElement(client);
                    fields["resourceId"] = JsonSerializer.SerializeToElement(resource);
                    if (fields.TryGetValue("principalId", out var principal) && principal.ValueKind == JsonValueKind.String)
                    { fields["principalId"] = JsonSerializer.SerializeToElement(GuidId(principal.GetString()!)); }
                    AddGrantScopes(row, fields);
                    var reference = new ExternalReference("oauth2PermissionGrant", Directory, id);
                    AddObject(reference, fields);
                    AddEdge("delegatedGrantClient", reference, new("servicePrincipal", Directory, client));
                    AddEdge("delegatedGrantResource", reference, new("servicePrincipal", Directory, resource));
                    if (fields.TryGetValue("principalId", out principal) && principal.ValueKind == JsonValueKind.String)
                    { AddEdge("delegatedGrantPrincipal", reference, new("user", Directory, principal.GetString()!)); }
                    var hasPrincipal = fields.TryGetValue("principalId", out principal) && principal.ValueKind == JsonValueKind.String;
                    if (!fields.TryGetValue("consentType", out var consent) || consent.ValueKind != JsonValueKind.String
                        || consent.GetString() is not ("AllPrincipals" or "Principal")
                        || (consent.GetString() == "Principal") != hasPrincipal)
                    { Error("SsoGrantConsentTypeUnknown"); }
                }
                else if (!IsChildSection(capability))
                {
                    id = GuidId(id);
                    var type = capability == "applicationsSso.applications" ? "application" : "servicePrincipal";
                    var reference = new ExternalReference(type, Directory, id);
                    var fields = Fields(row);
                    if (fields.TryGetValue("appId", out var appId) && appId.ValueKind == JsonValueKind.String)
                    {
                        fields["appId"] = JsonSerializer.SerializeToElement(GuidId(appId.GetString()!));
                    }
                    if (type == "application") { AddApplicationConfiguration(row, fields); }
                    else
                    {
                        foreach (var name in new[] { "appOwnerOrganizationId", "applicationTemplateId" })
                        {
                            if (fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String)
                            { fields[name] = JsonSerializer.SerializeToElement(GuidId(value.GetString()!)); }
                        }
                    }
                    AddObject(reference, fields);
                    if (type == "servicePrincipal" && fields.TryGetValue("appId", out appId) && appId.ValueKind == JsonValueKind.String)
                    {
                        AddEdge("servicePrincipalForApplication", reference, new("application", "appId", appId.GetString()!));
                    }
                }
                else if (parents.Add(id = GuidId(id)))
                {
                    if (parents.Count > 100000) { throw new GraphReadException("ObjectLimit"); }
                    try
                    {
                        await graph.PagesAsync(ChildPath(section, id), assignment =>
                        {
                            if (capability is ApplicationOwners or PrincipalOwners)
                            {
                                var ownerId = GuidId(RequiredString(assignment, "id"));
                                var ownerType = assignment.TryGetProperty("@odata.type", out var ownerKind) && ownerKind.ValueKind == JsonValueKind.String
                                    ? ownerKind.GetString() switch
                                    {
                                        "#microsoft.graph.user" => "user",
                                        "#microsoft.graph.servicePrincipal" => "servicePrincipal",
                                        _ => "directoryObject"
                                    } : "directoryObject";
                                if (ownerType == "directoryObject") { Error("SsoOwnerTypeUnknown"); }
                                AddEdge(capability == ApplicationOwners ? "applicationOwner" : "servicePrincipalOwner",
                                    new(capability == ApplicationOwners ? "application" : "servicePrincipal", Directory, id),
                                    new(ownerType, Directory, ownerId));
                                return Task.CompletedTask;
                            }
                            var assignmentId = RequiredString(assignment, "id");
                            var fields = Fields(assignment);
                            var principal = GuidId(RequiredString(assignment, "principalId"));
                            var resource = GuidId(RequiredString(assignment, "resourceId"));
                            var role = GuidId(RequiredString(assignment, "appRoleId"), allowEmpty: true);
                            if (resource != id) { throw new GraphReadException("SsoResourceMismatch"); }
                            var principalType = fields.TryGetValue("principalType", out var kind) ? kind.GetString() : null;
                            var targetType = principalType switch
                            {
                                "User" => "user",
                                "Group" => "group",
                                "ServicePrincipal" => "servicePrincipal",
                                _ => "directoryObject"
                            };
                            if (targetType == "directoryObject") { Error("SsoPrincipalTypeUnknown"); }
                            fields["principalId"] = JsonSerializer.SerializeToElement(principal);
                            fields["resourceId"] = JsonSerializer.SerializeToElement(resource);
                            fields["appRoleId"] = JsonSerializer.SerializeToElement(role);
                            var reference = new ExternalReference("appRoleAssignment", Directory, assignmentId);
                            AddObject(reference, fields);
                            AddEdge("appRoleAssignmentPrincipal", reference, new(targetType, Directory, principal));
                            AddEdge("appRoleAssignmentResource", reference, new("servicePrincipal", Directory, resource));
                            return Task.CompletedTask;
                        }, token);
                    }
                    catch (Exception e) when (IsDataError(e)) { Error(e is GraphReadException read ? read.Code : "GraphDataUnavailable"); }
                }
            }, token);
        }
        catch (Exception e) when (IsDataError(e)) { Error(e is GraphReadException read ? read.Code : "GraphDataUnavailable"); }
        var status = errors.Count == 0 ? CoverageStatus.Complete : objects.Count + edges.Count > 0 ? CoverageStatus.Partial : CoverageStatus.Failed;
        return new(objects.Values.ToArray(), edges.Values.ToArray(),
            new(sectionId, capability, status, scope, section.Attributes.Keys.ToArray(), section.Relations,
                status == CoverageStatus.Failed ? null : objects.Count, status == CoverageStatus.Failed ? null : edges.Count,
                [new("SsoMetadataOnly", "Visible metadata and explicit assignments only; neither effective access nor absence is established.")], errors), null);

        void Error(string code)
        {
            if (!errors.Any(e => e.Code == code)) { errors.Add(new(code, "Check the section permissions, visible scope and Graph availability, then relaunch.")); }
        }

        Dictionary<string, JsonElement> Fields(JsonElement row)
        {
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (name, definition) in section.Attributes)
            {
                if (!row.TryGetProperty(name, out var value)) { continue; }
                if (value.ValueKind != JsonValueKind.Null && !(definition.Type switch
                {
                    "string" => value.ValueKind == JsonValueKind.String,
                    "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "utc" => value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date) && date.Offset == TimeSpan.Zero,
                    _ => false
                })) { throw new GraphReadException("GraphDataUnavailable"); }
                fields.Add(name, value.Clone());
            }
            return fields;
        }

        void AddObject(ExternalReference reference, Dictionary<string, JsonElement> fields)
        {
            if (objects.Count >= 100000 && !objects.ContainsKey(reference)) { throw new GraphReadException("ObjectLimit"); }
            objects[reference] = new(sectionId, reference.Type, reference.Namespace, reference.ExternalId, DateTimeOffset.UtcNow, fields);
        }

        void AddEdge(string relation, ExternalReference from, ExternalReference to)
        {
            var key = (relation, from, to);
            if (edges.Count >= 150000 && !edges.ContainsKey(key)) { throw new GraphReadException("RelationshipLimit"); }
            edges[key] = new(sectionId, relation, from, to, DateTimeOffset.UtcNow);
        }
    }

    private static bool IsDataError(Exception e) => e is GraphReadException or HttpRequestException or JsonException or ContractException or InvalidOperationException;

    private static void AddApplicationConfiguration(JsonElement row, Dictionary<string, JsonElement> fields)
    {
        Array(row, "identifierUris", "identifierUriHashes", HashUri);
        NestedArray("web", "redirectUris", "webRedirectUriHashes", HashUri);
        NestedArray("spa", "redirectUris", "spaRedirectUriHashes", HashUri);
        NestedArray("publicClient", "redirectUris", "publicClientRedirectUriHashes", HashUri);
        Array(row, "appRoles", "appRoleDefinitions", Role);
        NestedArray("api", "oauth2PermissionScopes", "exposedScopes", Scope);
        Array(row, "requiredResourceAccess", "requestedPermissions", RequiredPermissions);

        void NestedArray(string parent, string property, string target, Func<JsonElement, IEnumerable<string>> convert)
        {
            if (!row.TryGetProperty(parent, out var value)) { return; }
            if (value.ValueKind == JsonValueKind.Null) { fields[target] = value.Clone(); return; }
            if (value.ValueKind != JsonValueKind.Object) { throw new GraphReadException("GraphDataUnavailable"); }
            Array(value, property, target, convert);
        }

        void Array(JsonElement parent, string property, string target, Func<JsonElement, IEnumerable<string>> convert)
        {
            if (!parent.TryGetProperty(property, out var value)) { return; }
            if (value.ValueKind == JsonValueKind.Null) { fields[target] = value.Clone(); return; }
            if (value.ValueKind != JsonValueKind.Array) { throw new GraphReadException("GraphDataUnavailable"); }
            var items = value.EnumerateArray().SelectMany(convert).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            fields[target] = JsonSerializer.SerializeToElement(items);
        }
    }

    private static void AddGrantScopes(JsonElement row, Dictionary<string, JsonElement> fields)
    {
        if (!row.TryGetProperty("scope", out var value)) { return; }
        if (value.ValueKind == JsonValueKind.Null) { fields["scopes"] = value.Clone(); return; }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 20000 } scopes)
        { throw new GraphReadException("GraphDataUnavailable"); }
        var names = scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (names.Any(name => name.Length > 500)) { throw new GraphReadException("GraphDataUnavailable"); }
        fields["scopes"] = JsonSerializer.SerializeToElement(names);
    }

    private static IEnumerable<string> HashUri(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 4096 } uri)
        { throw new GraphReadException("GraphDataUnavailable"); }
        return [Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri)))];
    }

    private static IEnumerable<string> Role(JsonElement value) =>
        [JsonSerializer.Serialize(new object?[] { GuidField(value, "id"), OptionalText(value, "value"), BooleanField(value, "isEnabled"),
            StringSet(value, "allowedMemberTypes") })];

    private static IEnumerable<string> Scope(JsonElement value) =>
        [JsonSerializer.Serialize(new object?[] { GuidField(value, "id"), OptionalText(value, "value"), BooleanField(value, "isEnabled"),
            RequiredString(value, "type") })];

    private static IEnumerable<string> RequiredPermissions(JsonElement value)
    {
        var resource = GuidField(value, "resourceAppId");
        if (!value.TryGetProperty("resourceAccess", out var accesses) || accesses.ValueKind != JsonValueKind.Array)
        { throw new GraphReadException("GraphDataUnavailable"); }
        return accesses.EnumerateArray().Select(access => JsonSerializer.Serialize(new[]
        {
            resource, RequiredString(access, "type") switch
            {
                "Role" => "Role",
                "Scope" => "Scope",
                _ => throw new GraphReadException("GraphDataUnavailable")
            },
            GuidField(access, "id")
        })).ToArray();
    }

    private static string GuidField(JsonElement value, string name) => GuidId(RequiredString(value, name));
    private static bool BooleanField(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? field.GetBoolean() : throw new GraphReadException("GraphDataUnavailable");
    private static string? OptionalText(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Null ? null : RequiredString(value, name);
    private static string[] StringSet(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Array)
        { throw new GraphReadException("GraphDataUnavailable"); }
        return field.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String && x.GetString() is { Length: > 0 and <= 500 } text
            ? text : throw new GraphReadException("GraphDataUnavailable")).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static JsonElement Values(JsonDocument page) => page.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array
        ? values : throw new GraphReadException("InvalidGraphPage");
    private static string RequiredString(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 and <= 500 } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new GraphReadException("MissingIdentifier");
    private static string GuidId(string value, bool allowEmpty = false) =>
        Guid.TryParse(value, out var id) && (allowEmpty || id != Guid.Empty) ? id.ToString() : throw new GraphReadException("MissingIdentifier");
}
