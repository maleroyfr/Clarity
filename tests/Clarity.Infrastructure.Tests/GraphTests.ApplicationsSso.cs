using System.Net;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Clarity.Infrastructure.Tests;

public sealed partial class GraphTests
{
    private const string SsoResource = "10000000-0000-0000-0000-000000000abc";
    private const string SsoApplication = "20000000-0000-0000-0000-000000000def";
    private const string SsoAppId = "30000000-0000-0000-0000-000000000abc";
    private const string SsoPrincipal = "40000000-0000-0000-0000-000000000def";
    private const string SsoOtherResource = "50000000-0000-0000-0000-000000000abc";

    [Theory]
    [InlineData("applicationsSso.applications", "applications", "application")]
    [InlineData("applicationsSso.servicePrincipals", "servicePrincipals", "servicePrincipal")]
    public async Task SsoMetadataIsAllowlistedAndNullModeDoesNotMeanNoSso(string capability, string path, string type)
    {
        var result = await SsoAsync(capability, r =>
        {
            r.Method.ShouldBe(HttpMethod.Get);
            r.RequestUri!.AbsolutePath.ShouldBe("/v1.0/" + path);
            r.RequestUri.Query.ShouldNotContain("Credentials");
            return Response($$$"""
                {"value":[{"id":"{{{SsoResource.ToUpperInvariant()}}}","appId":"{{{SsoAppId.ToUpperInvariant()}}}",
                "displayName":"Synthetic portal","preferredSingleSignOnMode":null,"accountEnabled":false,
                "passwordCredentials":[{"secretText":"never-retain"}],"keyCredentials":[{"key":"never-retain"}],
                "samlSingleSignOnSettings":{"relayState":"never-retain"}}]}
                """);
        });
        result.Result.Status.ShouldBe(CoverageStatus.Complete);
        var item = result.Objects.ShouldHaveSingleItem();
        item.Type.ShouldBe(type);
        item.ExternalId.ShouldBe(SsoResource);
        item.Attributes["appId"].GetString().ShouldBe(SsoAppId);
        JsonSerializer.Serialize(result).ShouldNotContain("never-retain");
        if (type == "servicePrincipal")
        {
            item.Attributes["preferredSingleSignOnMode"].ValueKind.ShouldBe(JsonValueKind.Null);
            item.Attributes.ContainsKey("appRoleAssignmentRequired").ShouldBeFalse();
            result.Relationships.ShouldHaveSingleItem().To.ShouldBe(new("application", "appId", SsoAppId));
        }
        else { result.Relationships.ShouldBeEmpty(); }
    }

    [Fact]
    public async Task ApplicationConfigurationRetainsNormalizedReferencesButNeverRawUrisOrCredentials()
    {
        var result = await SsoAsync("applicationsSso.applications", request =>
        {
            request.RequestUri!.Query.ShouldContain("requiredResourceAccess");
            request.RequestUri.Query.ShouldContain("web");
            request.RequestUri.Query.ShouldNotContain("Credentials");
            return Response($$"""
                {"value":[{"id":"{{SsoApplication}}","appId":"{{SsoAppId}}","isFallbackPublicClient":false,
                "identifierUris":["api://never-retain-identifier"],
                "web":{"redirectUris":["https://example.invalid/path?secret=never-retain"],"homePageUrl":"never-retain"},
                "spa":{"redirectUris":[]},"publicClient":null,
                "appRoles":[{"id":"{{SsoResource}}","value":"Synthetic.Read","isEnabled":true,
                  "allowedMemberTypes":["User","Application"],"description":"never-retain"}],
                "api":{"oauth2PermissionScopes":[{"id":"{{SsoPrincipal}}","value":"Synthetic.Scope","isEnabled":true,
                  "type":"User","adminConsentDescription":"never-retain"}]},
                "requiredResourceAccess":[{"resourceAppId":"{{SsoAppId}}","resourceAccess":[
                  {"id":"{{SsoPrincipal}}","type":"Scope"}]}],
                "passwordCredentials":[{"secretText":"never-retain"}]}]}
                """);
        });
        result.Result.Status.ShouldBe(CoverageStatus.Complete);
        var fields = result.Objects.ShouldHaveSingleItem().Attributes;
        fields["isFallbackPublicClient"].GetBoolean().ShouldBeFalse();
        fields["identifierUriHashes"].EnumerateArray().ShouldHaveSingleItem().GetString()!.Length.ShouldBe(64);
        fields["webRedirectUriHashes"].EnumerateArray().ShouldHaveSingleItem().GetString()!.Length.ShouldBe(64);
        fields["spaRedirectUriHashes"].GetArrayLength().ShouldBe(0);
        fields["publicClientRedirectUriHashes"].ValueKind.ShouldBe(JsonValueKind.Null);
        fields["appRoleDefinitions"].EnumerateArray().ShouldHaveSingleItem().GetString()!.ShouldContain(SsoResource);
        fields["exposedScopes"].EnumerateArray().ShouldHaveSingleItem().GetString()!.ShouldContain(SsoPrincipal);
        fields["requestedPermissions"].EnumerateArray().ShouldHaveSingleItem().GetString()
            .ShouldBe(JsonSerializer.Serialize(new[] { SsoAppId, "Scope", SsoPrincipal }));
        JsonSerializer.Serialize(result).ShouldNotContain("never-retain");
    }

    [Fact]
    public async Task MalformedApplicationConfigurationIsPartialRatherThanEmptyEvidence()
    {
        var result = await SsoAsync("applicationsSso.applications", _ => Response($$$"""
            {"value":[{"id":"{{{SsoResource}}}"},{"id":"{{{SsoApplication}}}",
            "web":{"redirectUris":["https://example.invalid/?secret=never-retain",42]}}]}
            """));
        result.Result.Status.ShouldBe(CoverageStatus.Partial);
        result.Result.Errors.ShouldHaveSingleItem().Code.ShouldBe("GraphDataUnavailable");
        result.Objects.ShouldHaveSingleItem().Attributes.ShouldNotContainKey("webRedirectUriHashes");
        JsonSerializer.Serialize(result).ShouldNotContain("never-retain");
    }

    [Fact]
    public async Task ApplicationConfigurationSetsAreIndependentOfResponseOrder()
    {
        var first = await SsoAsync("applicationsSso.applications", _ => Response(Payload(false)));
        var reordered = await SsoAsync("applicationsSso.applications", _ => Response(Payload(true)));
        var before = first.Objects.ShouldHaveSingleItem().Attributes;
        var after = reordered.Objects.ShouldHaveSingleItem().Attributes;
        foreach (var field in new[] { "webRedirectUriHashes", "appRoleDefinitions", "requestedPermissions" })
        { before[field].GetRawText().ShouldBe(after[field].GetRawText()); }

        static string Payload(bool reverse)
        {
            var roles = new[]
            {
                new { id = SsoResource, value = "Read", isEnabled = true, allowedMemberTypes = new[] { "User", "Application" } },
                new { id = SsoPrincipal, value = "Write", isEnabled = false, allowedMemberTypes = new[] { "User" } }
            };
            var permissions = new[]
            {
                new { id = SsoResource, type = "Role" },
                new { id = SsoPrincipal, type = "Scope" }
            };
            return JsonSerializer.Serialize(new
            {
                value = new[]
                {
                    new
                    {
                        id = SsoApplication,
                        web = new { redirectUris = reverse ? new[] { "https://two.example", "https://one.example" }
                            : new[] { "https://one.example", "https://two.example" } },
                        appRoles = reverse ? roles.Reverse().ToArray() : roles,
                        requiredResourceAccess = new[] { new { resourceAppId = SsoAppId,
                            resourceAccess = reverse ? permissions.Reverse().ToArray() : permissions } }
                    }
                }
            });
        }
    }

    [Theory]
    [InlineData("User", "user")]
    [InlineData("Group", "group")]
    [InlineData("ServicePrincipal", "servicePrincipal")]
    [InlineData("FutureType", "directoryObject")]
    [InlineData(null, "directoryObject")]
    public async Task SsoAssignmentsKeepExplicitTypedPrincipalsResourcesAndDistinctRoles(string? principalType, string expectedType)
    {
        var result = await SsoAsync("applicationsSso.appRoleAssignments",
            _ => SsoParents(SsoResource),
            r =>
            {
                r.RequestUri!.PathAndQuery.ShouldBe($"/v1.0/servicePrincipals/{SsoResource}/appRoleAssignedTo?$select=id,appRoleId,principalId,principalType,resourceId,createdDateTime");
                return Response($$"""{"value":[{{SsoAssignment("role-one", principalType)}}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/servicePrincipals/{{SsoResource}}/appRoleAssignedTo?$skiptoken=synthetic"}""");
            },
            _ => Response($$"""{"value":[{{SsoAssignment("role-two", principalType)}},{{SsoAssignment("role-two", principalType)}}]}"""));
        result.Result.Status.ShouldBe(expectedType == "directoryObject" ? CoverageStatus.Partial : CoverageStatus.Complete);
        result.Objects.Count.ShouldBe(2);
        result.Objects.ShouldAllBe(o => o.Type == "appRoleAssignment" && o.Attributes["appRoleId"].GetString() == Guid.Empty.ToString());
        result.Relationships.Count.ShouldBe(4);
        result.Relationships.Where(e => e.RelationType == "appRoleAssignmentPrincipal").ShouldAllBe(e => e.To == new ExternalReference(expectedType, "microsoft.graph", SsoPrincipal));
        result.Relationships.Where(e => e.RelationType == "appRoleAssignmentResource").ShouldAllBe(e => e.To == new ExternalReference("servicePrincipal", "microsoft.graph", SsoResource));
        result.Relationships.ShouldNotContain(e => e.RelationType == "memberOf");
    }

    [Theory]
    [InlineData("applicationsSso.applicationOwners", "applications", "application", "applicationOwner")]
    [InlineData("applicationsSso.servicePrincipalOwners", "servicePrincipals", "servicePrincipal", "servicePrincipalOwner")]
    public async Task OwnerReferencesPreserveTypesWithoutRetainingOwnerProperties(string capability, string path, string type, string relation)
    {
        var result = await SsoAsync(capability,
            request =>
            {
                request.RequestUri!.PathAndQuery.ShouldBe($"/v1.0/{path}?$select=id");
                return Response($$"""{"value":[{"id":"{{SsoResource}}"}]}""");
            },
            request =>
            {
                request.RequestUri!.PathAndQuery.ShouldBe($"/v1.0/{path}/{SsoResource}/owners?$select=id");
                return Response($$$"""
                    {"value":[{"@odata.type":"#microsoft.graph.user","id":"{{{SsoPrincipal}}}","userPrincipalName":"never-retain"},
                    {"@odata.type":"#microsoft.graph.servicePrincipal","id":"{{{SsoApplication}}}"},
                    {"@odata.type":"#microsoft.graph.futureType","id":"{{{SsoOtherResource}}}"}]}
                    """);
            });
        result.Result.Status.ShouldBe(CoverageStatus.Partial);
        result.Result.Errors.ShouldHaveSingleItem().Code.ShouldBe("SsoOwnerTypeUnknown");
        result.Objects.ShouldBeEmpty();
        result.Relationships.Count.ShouldBe(3);
        result.Relationships.ShouldAllBe(x => x.RelationType == relation && x.From == new ExternalReference(type, "microsoft.graph", SsoResource));
        result.Relationships.ShouldContain(x => x.To == new ExternalReference("user", "microsoft.graph", SsoPrincipal));
        result.Relationships.ShouldContain(x => x.To == new ExternalReference("servicePrincipal", "microsoft.graph", SsoApplication));
        result.Relationships.ShouldContain(x => x.To == new ExternalReference("directoryObject", "microsoft.graph", SsoOtherResource));
        JsonSerializer.Serialize(result).ShouldNotContain("never-retain");
    }

    [Fact]
    public async Task DelegatedGrantsStayDistinctFromRequestedPermissionsAndExplicitAssignments()
    {
        var result = await SsoAsync("applicationsSso.delegatedGrants", request =>
        {
            request.RequestUri!.PathAndQuery.ShouldBe("/v1.0/oauth2PermissionGrants?$select=id,clientId,resourceId,principalId,consentType,scope");
            return Response($$$"""
                {"value":[{"id":"synthetic-grant-1","clientId":"{{{SsoResource}}}","resourceId":"{{{SsoApplication}}}",
                  "principalId":"{{{SsoPrincipal}}}","consentType":"Principal","scope":"User.Read Group.Read User.Read",
                  "unrelated":"never-retain"},
                 {"id":"synthetic-grant-2","clientId":"{{{SsoResource}}}","resourceId":"{{{SsoApplication}}}",
                  "principalId":null,"consentType":"AllPrincipals","scope":""}]}
                """);
        });
        result.Result.Status.ShouldBe(CoverageStatus.Complete);
        result.Objects.Count.ShouldBe(2);
        var grant = result.Objects.Single(x => x.ExternalId == "synthetic-grant-1");
        grant.Type.ShouldBe("oauth2PermissionGrant");
        grant.Attributes["scopes"].EnumerateArray().Select(x => x.GetString()).ShouldBe(["Group.Read", "User.Read"]);
        result.Relationships.Count.ShouldBe(5);
        result.Relationships.ShouldContain(x => x.RelationType == "delegatedGrantPrincipal"
            && x.To == new ExternalReference("user", "microsoft.graph", SsoPrincipal));
        result.Relationships.ShouldNotContain(x => x.RelationType == "appRoleAssignmentPrincipal");
        JsonSerializer.Serialize(result).ShouldNotContain("never-retain");

        var inconsistent = await SsoAsync("applicationsSso.delegatedGrants", _ => Response($$"""
            {"value":[{"id":"synthetic-grant-3","clientId":"{{SsoResource}}","resourceId":"{{SsoApplication}}",
              "principalId":null,"consentType":"Principal","scope":"User.Read"}]}
            """));
        inconsistent.Result.Status.ShouldBe(CoverageStatus.Partial);
        inconsistent.Result.Errors.ShouldHaveSingleItem().Code.ShouldBe("SsoGrantConsentTypeUnknown");
    }

    [Fact]
    public async Task SsoPartialParentsAndPagesPreserveSuccessWithoutInferringAssignmentsOrAbsence()
    {
        var partial = await SsoAsync("applicationsSso.appRoleAssignments",
            _ => SsoParents(SsoOtherResource, SsoResource),
            _ => Response("never-retain", HttpStatusCode.Forbidden),
            _ => Response($$"""{"value":[{{SsoAssignment("assignment", "User")}}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/servicePrincipals/{{SsoResource}}/appRoleAssignedTo?$skiptoken=more"}"""),
            _ => Response("never-retain", HttpStatusCode.Forbidden));
        partial.Result.Status.ShouldBe(CoverageStatus.Partial);
        partial.Objects.ShouldHaveSingleItem();
        partial.Result.Errors.ShouldHaveSingleItem().Code.ShouldBe("MissingPermission");
        JsonSerializer.Serialize(partial).ShouldNotContain("never-retain");
        var mismatch = await SsoAsync("applicationsSso.appRoleAssignments", _ => SsoParents(SsoOtherResource),
            _ => Response($$"""{"value":[{{SsoAssignment("wrong-resource", "Group")}}]}"""));
        mismatch.Result.Status.ShouldBe(CoverageStatus.Failed);
        mismatch.Result.Errors.ShouldHaveSingleItem().Code.ShouldBe("SsoResourceMismatch");
        mismatch.Objects.ShouldBeEmpty();
        var failed = await SsoAsync("applicationsSso.applications", _ => Response("", HttpStatusCode.Forbidden));
        failed.Result.ObjectCount.ShouldBeNull();
        var empty = await SsoAsync("applicationsSso.appRoleAssignments", _ => Response("""{"value":[]}"""));
        empty.Result.Status.ShouldBe(CoverageStatus.Complete);
        empty.Result.ObjectCount.ShouldBe(0);
        empty.Relationships.ShouldBeEmpty();
        var unsafePage = await SsoAsync("applicationsSso.applications",
            _ => Response("""{"value":[],"@odata.nextLink":"https://graph.microsoft.com/beta/applications"}"""));
        unsafePage.Result.Errors.ShouldHaveSingleItem().Code.ShouldBe("UnsafeGraphLink");
    }

    [SqlFact]
    public async Task SsoAccessChecksUseSelectedFieldsAndDistinguishUntestedChildren()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        using var http = new SyntheticGraph(_ => Organization(),
            r => { r.RequestUri!.Query.ShouldContain("signInAudience"); return Response("""{"value":[]}"""); },
            r => { r.RequestUri!.Query.ShouldContain("preferredSingleSignOnMode"); return Response("never-retain", HttpStatusCode.Forbidden); },
            _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""),
            _ => Organization(), _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""), _ => SsoParents(SsoResource),
            r => { r.RequestUri!.AbsolutePath.ShouldEndWith("/appRoleAssignedTo"); return Response("never-retain", HttpStatusCode.Forbidden); },
            _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""));
        var service = new GraphDiscoveryService(fixture.Factory, fixture.Access, fixture.Scope, Catalog, new SyntheticSessions(http.Transport));
        var connection = await service.ConnectAsync(fixture.Project.Id, environment.Id, "Synthetic apps", producerId: ApplicationsSsoCollector.ProducerId);
        var other = await fixture.OtherWorkspaceAsync();
        await Should.ThrowAsync<AccessDeniedException>(() => new GraphDiscoveryService(other.Factory, other.Access, other.Scope, Catalog,
            new SyntheticSessions(http.Transport)).LaunchAsync(other.Project.Id, environment.Id, connection, Guid.NewGuid(), Scope, ["applicationsSso.applications"]));
        await Should.ThrowAsync<AccessDeniedException>(() => new GraphDiscoveryService(other.Factory, other.Access, other.Scope, Catalog,
            new SyntheticSessions(http.Transport)).TestAsync(other.Project.Id, environment.Id, connection));
        http.Calls.ShouldBe(0);
        var checks = (await service.TestAsync(fixture.Project.Id, environment.Id, connection)).ToDictionary(x => x.CapabilityId);
        checks["applicationsSso.applications"].Available.ShouldBeTrue();
        checks["applicationsSso.servicePrincipals"].Code.ShouldBe("MissingPermission");
        checks["applicationsSso.appRoleAssignments"].Available.ShouldBeFalse();
        checks["applicationsSso.appRoleAssignments"].Code.ShouldBe("SsoAssignmentsNotTested");
        checks["applicationsSso.applicationOwners"].Code.ShouldBe("SsoOwnersNotTested");
        checks["applicationsSso.servicePrincipalOwners"].Code.ShouldBe("SsoOwnersNotTested");
        checks["applicationsSso.delegatedGrants"].Permissions.ShouldBe(["Directory.Read.All"]);
        checks.Values.Where(x => x.CapabilityId != "applicationsSso.delegatedGrants")
            .ShouldAllBe(x => x.Permissions.SequenceEqual(new[] { "Application.Read.All" }));
        checks = (await service.TestAsync(fixture.Project.Id, environment.Id, connection)).ToDictionary(x => x.CapabilityId);
        checks["applicationsSso.appRoleAssignments"].Code.ShouldBe("MissingPermission");
        http.Calls.ShouldBe(15);
    }

    [SqlFact]
    public async Task SsoGraphPublicationAndQualifiedHistoryStayIndependentAuthorizedAndWorkspaceScoped()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        using var http = new SyntheticGraph(
            _ => Organization(), _ => SsoMetadata("saml"), _ => SsoParents(SsoResource),
            _ => Response($$"""{"value":[{{SsoAssignment("synthetic-role", "User")}}]}"""),
            _ => Organization(), _ => Response($$$"""
                {"value":[{"id":"{{{SsoApplication}}}","appId":"{{{SsoAppId.ToUpperInvariant()}}}","displayName":"Synthetic registration",
                "web":{"redirectUris":["https://example.invalid/?secret=never-retain"]},
                "passwordCredentials":[{"secretText":"never-retain"}]}]}
                """),
            _ => Organization(), _ => Response($$"""{"value":[{"id":"{{SsoPrincipal}}"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/delta?$deltatoken=synthetic"}"""),
            _ => Organization(), _ => SsoMetadata("saml"),
            _ => Organization(), _ => SsoMetadata("oidc", next: true), _ => Response("never-retain", HttpStatusCode.Forbidden),
            _ => SsoParents(SsoResource), _ => Response("never-retain", HttpStatusCode.Forbidden),
            _ => Organization(), _ => SsoMetadata("oidc"),
            _ => Organization(), _ => Response("""{"value":[]}"""), _ => Response("""{"value":[]}"""));
        var sessions = new SyntheticSessions(http.Transport);
        var service = new GraphDiscoveryService(fixture.Factory, fixture.Access, fixture.Scope, Catalog, sessions);
        var connection = await service.ConnectAsync(fixture.Project.Id, environment.Id, "Synthetic apps", producerId: ApplicationsSsoCollector.ProducerId);
        var directory = await service.ConnectAsync(fixture.Project.Id, environment.Id, "Synthetic directory");
        connection.ShouldNotBe(directory);
        await Should.ThrowAsync<ArgumentException>(() => service.LaunchAsync(fixture.Project.Id, environment.Id, directory, Guid.NewGuid(), Scope, ["applicationsSso.servicePrincipals"]));
        var processor = new CollectionJobProcessor(new SqlJobQueue(fixture.ConnectionString, TimeProvider.System),
            [Handler(sessions, new MemoryArtifactStore())], NullLogger<CollectionJobProcessor>.Instance);
        var operation = Guid.NewGuid();
        string[] sections = ["applicationsSso.servicePrincipals", "applicationsSso.appRoleAssignments"];
        await service.LaunchAsync(fixture.Project.Id, environment.Id, connection, operation, Scope, sections);
        await service.LaunchAsync(fixture.Project.Id, environment.Id, connection, operation, Scope, sections);
        await processor.ProcessOneAsync(default);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        (await db.CollectionJobs.SingleAsync()).State.ShouldBe(CollectionRunState.Completed);
        (await db.CollectionRuns.SingleAsync()).Channel.ShouldBe(CollectionChannel.Graph);
        (await db.InventoryRelationships.SingleAsync(x => x.RelationType == "servicePrincipalForApplication")).ToMethod.ShouldBe(EndpointResolution.Pending);
        (await db.InventoryRelationships.SingleAsync(x => x.RelationType == "appRoleAssignmentPrincipal")).ToMethod.ShouldBe(EndpointResolution.Pending);
        await CollectAsync(connection, ["applicationsSso.applications"]);
        await CollectAsync(directory, ["entra.users"]);
        var applicationLink = await db.InventoryRelationships.AsNoTracking().SingleAsync(x => x.RelationType == "servicePrincipalForApplication");
        applicationLink.ToMethod.ShouldBe(EndpointResolution.Alternate);
        applicationLink.FromObjectId.ShouldNotBe(applicationLink.ToObjectId);
        var uriEvidence = await db.CurrentValues.AsNoTracking().SingleAsync(x =>
            x.ObjectId == applicationLink.ToObjectId && x.Field == "webRedirectUriHashes");
        uriEvidence.ValueJson.ShouldNotContain("never-retain");
        using var uriDocument = JsonDocument.Parse(uriEvidence.ValueJson);
        uriDocument.RootElement.GetArrayLength().ShouldBe(1);
        (await db.InventoryRelationships.AsNoTracking().SingleAsync(x => x.RelationType == "appRoleAssignmentPrincipal")).ToMethod.ShouldBe(EndpointResolution.Primary);
        var subject = applicationLink.FromObjectId!.Value;
        var observation = await db.ObjectObservations.SingleAsync(x => x.ObjectId == subject);
        var priorities = new ApplicationPriorityService(fixture.Factory, fixture.Access, fixture.Scope);
        var priorityState = await priorities.ReadAsync(fixture.Project.Id, subject);
        priorityState.Current.ShouldBeNull();
        var priority = new ApplicationPriorityInput(Guid.NewGuid(), 0, priorityState.MetadataFingerprint, ApplicationPriorityValue.High,
            "Synthetic owner", "Critical to the migration.");
        await Should.ThrowAsync<ArgumentException>(() => priorities.RecordAsync(fixture.Project.Id, subject,
            priority with { Priority = (ApplicationPriorityValue)999 }));
        await Should.ThrowAsync<ArgumentException>(() => priorities.RecordAsync(fixture.Project.Id, subject,
            priority with { ResponsibleOwner = new string('x', 201) }));
        await priorities.RecordAsync(fixture.Project.Id, subject, priority);
        await priorities.RecordAsync(fixture.Project.Id, subject, priority);
        var priorityRecord = (await priorities.ReadAsync(fixture.Project.Id, subject)).Current.ShouldNotBeNull();
        (priorityRecord.Priority, priorityRecord.ResponsibleOwner, priorityRecord.Revision)
            .ShouldBe((ApplicationPriorityValue.High, "Synthetic owner", 1L));
        await Should.ThrowAsync<ConflictException>(() => priorities.RecordAsync(fixture.Project.Id, subject, priority with { Reason = "Changed" }));
        await Should.ThrowAsync<ConflictException>(() => priorities.RecordAsync(fixture.Project.Id, subject, priority with { OperationId = Guid.NewGuid() }));
        var register = new DecisionRegisterService(fixture.Factory, fixture.Access, fixture.Scope);
        var priorityRow = (await register.PageAsync(fixture.Project.Id, EnvironmentRole.Source, DecisionKind.ApplicationPriority, false, new())).Items
            .ShouldHaveSingleItem();
        (priorityRow.ValueKey, priorityRow.Detail).ShouldBe(("ApplicationPriority_High", "Synthetic owner"));
        var qualifications = new SsoQualificationService(fixture.Factory, fixture.Access, fixture.Scope);
        var initial = await qualifications.ReadAsync(fixture.Project.Id, subject);
        var input = new SsoQualificationInput(Guid.NewGuid(), 0, initial.MetadataFingerprint, SsoDependencyValue.Required, SsoProtocol.Saml,
            "Synthetic portal depends on the source identity provider; adapt its federation.", "Synthetic workshop SSO-1", observation.Id);
        await qualifications.RecordAsync(fixture.Project.Id, subject, input);
        await qualifications.RecordAsync(fixture.Project.Id, subject, input);
        var recorded = (await qualifications.ReadAsync(fixture.Project.Id, subject)).Current!;
        recorded.Revision.ShouldBe(1);
        recorded.EnvironmentId.ShouldBe(environment.Id);
        recorded.AuthorTenantId.ShouldBe(fixture.Identity.TenantId);
        recorded.AuthorObjectId.ShouldBe(fixture.Identity.ObjectId);
        recorded.RecordedAtUtc.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-2));
        await Should.ThrowAsync<ConflictException>(() => qualifications.RecordAsync(fixture.Project.Id, subject, input with { Reason = "Changed replay" }));
        await Should.ThrowAsync<ConflictException>(() => qualifications.RecordAsync(fixture.Project.Id, subject, input with { OperationId = Guid.NewGuid() }));
        var otherEvidence = await db.ObjectObservations.FirstAsync(x => x.ObjectId != subject);
        await Should.ThrowAsync<AccessDeniedException>(() => qualifications.RecordAsync(fixture.Project.Id, subject,
            input with { OperationId = Guid.NewGuid(), ExpectedRevision = 1, EvidenceObservationId = otherEvidence.Id }));

        await CollectAsync(connection, ["applicationsSso.servicePrincipals"]);
        (await qualifications.ReadAsync(fixture.Project.Id, subject)).NeedsReview.ShouldBeFalse();
        await CollectAsync(connection, sections);
        (await qualifications.ReadAsync(fixture.Project.Id, subject)).NeedsReview.ShouldBeFalse();
        (await db.CurrentValues.AsNoTracking().SingleAsync(x => x.ObjectId == subject && x.Field == "preferredSingleSignOnMode")).ValueJson.ShouldBe("\"saml\"");
        (await db.InventoryRelationships.AsNoTracking().SingleAsync(x => x.RelationType == "appRoleAssignmentPrincipal")).IsCurrent.ShouldBeTrue();
        (await db.SectionRuns.CountAsync(x => x.Coverage == CoverageStatus.Partial)).ShouldBe(1);
        await CollectAsync(connection, ["applicationsSso.servicePrincipals"]);
        var changed = await qualifications.ReadAsync(fixture.Project.Id, subject);
        changed.NeedsReview.ShouldBeTrue();
        (await priorities.ReadAsync(fixture.Project.Id, subject)).NeedsReview.ShouldBeFalse();
        changed.Current!.Id.ShouldBe(recorded.Id);
        (await db.CurrentValues.SingleAsync(x => x.ObjectId == subject && x.Field == "preferredSingleSignOnMode")).ValueJson.ShouldBe("\"oidc\"");
        await db.CurrentValues.Where(x => x.ObjectId == subject && x.Field == "preferredSingleSignOnMode")
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Conflicting, true));
        await new DecisionRegisterService(fixture.Factory, fixture.Access, fixture.Scope).RecomputeAsync(fixture.Project.Id);
        (await qualifications.ReadAsync(fixture.Project.Id, subject)).NeedsReview.ShouldBeTrue();
        await db.CurrentValues.Where(x => x.ObjectId == subject && x.Field == "preferredSingleSignOnMode")
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Conflicting, false));
        await Should.ThrowAsync<ConflictException>(() => qualifications.RecordAsync(fixture.Project.Id, subject,
            input with { OperationId = Guid.NewGuid(), ExpectedRevision = 1 }));
        var second = input with
        {
            OperationId = Guid.NewGuid(),
            ExpectedRevision = 1,
            MetadataFingerprint = changed.MetadataFingerprint,
            Value = SsoDependencyValue.Unknown,
            Protocol = SsoProtocol.Unknown,
            Reason = "Synthetic follow-up needs confirmation.",
            EvidenceObservationId = null
        };
        await qualifications.RecordAsync(fixture.Project.Id, subject, second);
        var history = await qualifications.HistoryAsync(fixture.Project.Id, subject, new(1, 1));
        history.TotalCount.ShouldBe(2);
        history.Items.ShouldHaveSingleItem().Id.ShouldBe(recorded.Id);
        history.Items[0].EvidenceObservationId.ShouldBe(observation.Id);
        (await db.AuditEvents.CountAsync(x => x.Action == "SsoQualification.Recorded")).ShouldBe(2);
        (await db.MappingDecisions.CountAsync()).ShouldBe(0);
        (await db.InventoryRelationships.ToListAsync()).ShouldAllBe(x => x.Origin == RelationshipOrigin.Observed);
        await CollectAsync(connection, sections);
        (await db.InventoryObjects.AsNoTracking().SingleAsync(x => x.Id == subject)).Presence.ShouldBe(InventoryPresence.Observed);
        (await db.InventoryRelationships.AsNoTracking().SingleAsync(x => x.RelationType == "appRoleAssignmentPrincipal")).IsCurrent.ShouldBeFalse();
        var assignmentChange = await qualifications.ReadAsync(fixture.Project.Id, subject);
        assignmentChange.Current!.Revision.ShouldBe(2);
        assignmentChange.NeedsReview.ShouldBeTrue();

        var other = await fixture.OtherWorkspaceAsync();
        var outsider = new SsoQualificationService(other.Factory, other.Access, other.Scope);
        await Should.ThrowAsync<AccessDeniedException>(() => new ApplicationPriorityService(other.Factory, other.Access, other.Scope)
            .ReadAsync(other.Project.Id, subject));
        await Should.ThrowAsync<AccessDeniedException>(() => outsider.ReadAsync(other.Project.Id, subject));
        await Should.ThrowAsync<AccessDeniedException>(() => outsider.HistoryAsync(other.Project.Id, subject, new()));
        await Should.ThrowAsync<AccessDeniedException>(() => outsider.RecordAsync(other.Project.Id, subject, second));
        await using (var outside = await other.Factory.CreateDbContextAsync())
        {
            (await outside.Assessments.IgnoreQueryFilters().CountAsync()).ShouldBe(0);
            (await outside.Assessments.IgnoreQueryFilters().Where(x => x.Id == recorded.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.Reason, "Forbidden"))).ShouldBe(0);
            outside.Assessments.Add(new Assessment
            {
                WorkspaceId = fixture.Workspace.Id,
                ProjectId = fixture.Project.Id,
                EnvironmentId = environment.Id,
                ObjectId = subject,
                Revision = 3,
                Reason = "Forbidden",
                MetadataFingerprint = second.MetadataFingerprint
            });
            await Should.ThrowAsync<DbUpdateException>(() => outside.SaveChangesAsync());
        }
        await db.Members.ExecuteUpdateAsync(update => update.SetProperty(x => x.Role, WorkspaceRole.Reader));
        (await qualifications.HistoryAsync(fixture.Project.Id, subject, new())).TotalCount.ShouldBe(2);
        (await priorities.HistoryAsync(fixture.Project.Id, subject, new())).TotalCount.ShouldBe(1);
        await Should.ThrowAsync<AccessDeniedException>(() => priorities.RecordAsync(fixture.Project.Id, subject, priority));
        await Should.ThrowAsync<AccessDeniedException>(() => qualifications.RecordAsync(fixture.Project.Id, subject, second));
        await using (var administrator = PersistenceTests.Create(fixture.AdministratorConnectionString, [fixture.Workspace.Id]))
        {
            // Members of a live client cannot be deleted; reassigning the row revokes this identity's membership.
            await administrator.Members.ExecuteUpdateAsync(update => update.SetProperty(x => x.ObjectId, x => Guid.NewGuid()));
        }
        await Should.ThrowAsync<AccessDeniedException>(() => qualifications.ReadAsync(fixture.Project.Id, subject));
        var adminScope = new WorkspaceScope(fixture.Identity, [], true);
        var adminFactory = new TestContextFactory(fixture.ConnectionString, adminScope);
        await Should.ThrowAsync<AccessDeniedException>(() => new SsoQualificationService(adminFactory,
            new StoredProjectAccess(adminFactory, adminScope), adminScope).ReadAsync(fixture.Project.Id, subject));
        http.Calls.ShouldBe(20);

        async Task CollectAsync(Guid source, string[] selection)
        {
            await service.LaunchAsync(fixture.Project.Id, environment.Id, source, Guid.NewGuid(), Scope, selection);
            await processor.ProcessOneAsync(default);
        }
    }

    private static HttpResponseMessage SsoParents(params string[] ids) =>
        Response(JsonSerializer.Serialize(new { value = ids.Select(id => new { id }) }));

    private static string SsoAssignment(string id, string? type) => JsonSerializer.Serialize(new
    {
        id,
        principalId = SsoPrincipal,
        principalType = type,
        resourceId = SsoResource,
        appRoleId = Guid.Empty.ToString(),
        createdDateTime = "2026-01-01T00:00:00Z"
    });

    private static HttpResponseMessage SsoMetadata(string mode, bool next = false) => Response($$"""
        {"value":[{"id":"{{SsoResource}}","appId":"{{SsoAppId}}","displayName":"Synthetic portal","preferredSingleSignOnMode":"{{mode}}"}]
        {{(next ? ",\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/servicePrincipals?$skiptoken=synthetic\"" : "")}}}
        """);

    private static async Task<GraphSectionData> SsoAsync(string capability, params Func<HttpRequestMessage, HttpResponseMessage>[] pages)
    {
        using var http = new SyntheticGraph(pages);
        var data = await new ApplicationsSsoCollector(Catalog).CollectAsync(http.Transport, capability, Scope, TestContext.Current.CancellationToken);
        http.Calls.ShouldBe(pages.Length);
        data.Result.Warnings.ShouldContain(x => x.Code == "SsoMetadataOnly");
        await ValidateAsync(data, ApplicationsSsoCollector.ProducerId);
        return data;
    }
}
