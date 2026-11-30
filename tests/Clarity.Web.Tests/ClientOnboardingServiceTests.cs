using System.Security.Claims;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Clarity.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class ClientOnboardingServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_is_idempotent_and_creator_access_requires_explicit_opt_in(bool grant)
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        await using var scope = app.Services.CreateAsyncScope();
        SetIdentity(scope.ServiceProvider, "platform-admin");
        var service = scope.ServiceProvider.GetRequiredService<FoundationService>();
        var authorization = scope.ServiceProvider.GetRequiredService<WorkspaceAuthorization>();
        var operation = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;

        await service.CreateWorkspaceAsync(operation, " Contoso ", grant, ct);
        await service.CreateWorkspaceAsync(operation, "Contoso", grant, ct);
        await authorization.RefreshAsync(ct);
        authorization.Allows(operation, WorkspaceOperation.Read).ShouldBe(grant);

        await using var db = app.CreateUnscopedContext();
        (await db.Workspaces.CountAsync(x => x.Id == operation, ct)).ShouldBe(1);
        var members = await db.Members.Where(x => x.WorkspaceId == operation).ToListAsync(ct);
        members.Count.ShouldBe(grant ? 1 : 0);
        if (grant)
        {
            members[0].ObjectId.ShouldBe(DevelopmentAuthenticationHandler.Personas["platform-admin"]);
            members[0].Role.ShouldBe(WorkspaceRole.WorkspaceManager);
        }
        (await db.Projects.IgnoreQueryFilters().CountAsync(x => x.WorkspaceId == operation, ct)).ShouldBe(0);
        var audits = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.WorkspaceId == operation).ToListAsync(ct);
        audits.Count(x => x.Action == "WorkspaceCreated").ShouldBe(1);
        audits.Count(x => x.Action == "WorkspaceCreatorAccessGranted").ShouldBe(grant ? 1 : 0);
        audits.ShouldAllBe(x => x.ActorObjectId == DevelopmentAuthenticationHandler.Personas["platform-admin"]
            && !string.IsNullOrWhiteSpace(x.CorrelationId));

        await Should.ThrowAsync<ConflictException>(() => service.CreateWorkspaceAsync(operation, "Contoso", !grant, ct));
        await Should.ThrowAsync<ConflictException>(() => service.CreateWorkspaceAsync(operation, "Fabrikam", grant, ct));
    }

    [Fact]
    public async Task Retry_does_not_restore_a_creator_role_changed_after_creation()
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        await using var scope = app.Services.CreateAsyncScope();
        SetIdentity(scope.ServiceProvider, "platform-admin");
        var service = scope.ServiceProvider.GetRequiredService<FoundationService>();
        var operation = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        await service.CreateWorkspaceAsync(operation, "Contoso", true, ct);
        await service.SetMemberAsync(operation, new(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas["platform-admin"]), WorkspaceRole.Reader, ct);
        await service.CreateWorkspaceAsync(operation, "Contoso", true, ct);

        await using var db = app.CreateUnscopedContext();
        (await db.Members.SingleAsync(x => x.WorkspaceId == operation, ct)).Role.ShouldBe(WorkspaceRole.Reader);
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("consultant")]
    [InlineData("reader")]
    public async Task Non_admin_cannot_create_a_client_or_opt_into_access(string persona)
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        await using var scope = app.Services.CreateAsyncScope();
        SetIdentity(scope.ServiceProvider, persona);
        var service = scope.ServiceProvider.GetRequiredService<FoundationService>();
        var operation = Guid.NewGuid();
        await Should.ThrowAsync<AccessDeniedException>(() => service.CreateWorkspaceAsync(operation, "Contoso", true, TestContext.Current.CancellationToken));
        await using var db = app.CreateUnscopedContext();
        (await db.Workspaces.AnyAsync(x => x.Id == operation, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await db.Members.AnyAsync(x => x.WorkspaceId == operation, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Invalid_identity_step_has_no_persistent_effect(string name)
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        await using var scope = app.Services.CreateAsyncScope();
        SetIdentity(scope.ServiceProvider, "platform-admin");
        var service = scope.ServiceProvider.GetRequiredService<FoundationService>();
        var operation = Guid.NewGuid();
        await Should.ThrowAsync<ArgumentException>(() => service.CreateWorkspaceAsync(operation, name, true, TestContext.Current.CancellationToken));
        await Should.ThrowAsync<ArgumentException>(() => service.CreateWorkspaceAsync(operation, new string('x', 201), true, TestContext.Current.CancellationToken));
        await using var db = app.CreateUnscopedContext();
        (await db.Workspaces.AnyAsync(x => x.Id == operation, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    private static void SetIdentity(IServiceProvider services, string persona) =>
        services.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("tid", DevelopmentAuthenticationHandler.SyntheticTenant.ToString()),
                new Claim("oid", DevelopmentAuthenticationHandler.Personas[persona].ToString()),
                new Claim(ClaimTypes.Name, persona)
            ], DevelopmentAuthenticationHandler.SchemeName))
        };
}
