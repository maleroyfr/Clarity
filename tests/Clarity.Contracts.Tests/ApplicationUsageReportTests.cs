using System.Text;
using System.Text.Json;
using Clarity.Contracts;
using Shouldly;

namespace Clarity.Contracts.Tests;

public sealed class ApplicationUsageReportTests
{
    private const string Tenant = "00000000-0000-0000-0000-0000000000aa";
    private const string Application = "00000000-0000-0000-0000-000000000011";
    private const string User = "00000000-0000-0000-0000-000000000012";
    private const string LegacyHeader = "AppDisplayName,AppId,NombreConnexions,UtilisateursUniques,PremiereConnexion,DerniereConnexion,DetailUsers,Unexpected";
    private const string V2Header = "QueryVersion,SourceTenantId,WindowStartUtc,WindowEndUtc,ExportedAtUtc,DomainFilter,ExcludedOwnerTenantIds,SampleLimit,AppId,AppDisplayName,SuccessfulSignInEvents,FailedSignInEvents,UnknownOutcomeEvents,IdentifiableUsers,UnidentifiedEvents,FirstSignInUtc,LastSignInUtc,SampleStatus,DetailUsers";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly DateTimeOffset End = DateTimeOffset.Parse("2026-02-01T00:00:00Z");
    private static readonly DateTimeOffset Export = DateTimeOffset.Parse("2026-02-02T00:00:00Z");
    private static readonly ApplicationUsageContext Legacy = new(ApplicationUsageFormat.Legacy, Guid.Parse(Tenant),
        Start, End, Export, "CONTOSO.EXAMPLE", [], 2, false, true);

    [Fact]
    public void AggregateOnlyPreservesSeparateLegacyRowsAndNeverRetainsUserOrUnknownCells()
    {
        var users = $$"""[{"UserId":"{{User}}","UserPrincipalName":"Adele@contoso.example","DisplayName":"Adele Vance"}]""";
        var csv = Csv(LegacyHeader,
            ["Old label", Application, "10", "4", "2026-01-02T00:00:00Z", "2026-01-03T00:00:00Z", users, "private@contoso.example"],
            ["New label", Application, "3", "2", "2026-01-04T00:00:00Z", "2026-01-05T00:00:00Z", "[]", ""],
            ["Bad row", Application, "another.person@contoso.example", "1", "", "", "", ""]);
        var result = ApplicationUsageReport.Convert(csv, Legacy);

        result.Context.DomainFilter.ShouldBe("contoso.example");
        (result.Diagnostics.DataRows, result.Diagnostics.UsableRows, result.Diagnostics.RejectedRows, result.Diagnostics.IgnoredColumns)
            .ShouldBe((3, 2, 1, 1));
        result.Diagnostics.Issues.ShouldBe([new ReportRowIssue(4, "NombreConnexions", "InvalidCount")]);
        result.Rows.Select(x => x.AppDisplayName).ShouldBe(["Old label", "New label"]);
        result.Rows.Select(x => x.MixedEvents).ShouldBe([10, 3]);
        result.Rows.ShouldAllBe(x => x.SuccessfulEvents == null && x.FailedEvents == null && x.Users.Count == 0);
        result.Rows[0].SampleCoverage.ShouldBe(UsageSampleCoverage.Unknown);
        var retained = Encoding.UTF8.GetString(result.RetainedContent);
        retained.ShouldNotContain("DetailUsers");
        retained.ShouldNotContain("contoso.example");
        retained.ShouldNotContain(User);
        retained.ShouldNotContain("Unexpected");
        ApplicationUsageReport.Convert(result.RetainedContent, Legacy).Rows.Count.ShouldBe(2);
    }

    [Fact]
    public void UserDetailRequiresOptInAndLegacyCapCannotProveCompleteness()
    {
        var users = $$"""[{"UserId":"{{User}}","UserPrincipalName":"Adele@contoso.example"},{"UPN":"Alex@contoso.example"}]""";
        var csv = Csv(LegacyHeader, ["App", Application, "8", "4", "", "", users, ""]);
        var result = ApplicationUsageReport.Convert(csv, Legacy with { RetainUserDetails = true });

        result.RetainedContent.ShouldBe(csv);
        result.Rows.Single().SampleCoverage.ShouldBe(UsageSampleCoverage.PossiblyTruncated);
        result.Rows.Single().Users.ShouldBe([
            new ApplicationUsageUser(User, "adele@contoso.example", null),
            new ApplicationUsageUser(null, "alex@contoso.example", null)]);
        result.Rows.Single().IdentifiableUsers.ShouldBe(4);
    }

    [Fact]
    public void ImprovedContractKeepsOutcomesDistinctAndSanitizationProducesAReimportableAggregate()
    {
        var context = Legacy with { Format = ApplicationUsageFormat.SigninV2 };
        var users = $$"""[{"UserId":"{{User}}","UserPrincipalName":"Adele@contoso.example"}]""";
        var csv = Csv(V2Header, V2Row("0", "7", "1", "1", "0", "Complete", users));
        var result = ApplicationUsageReport.Convert(csv, context);

        (result.Rows.Single().SuccessfulEvents, result.Rows.Single().FailedEvents, result.Rows.Single().UnknownOutcomeEvents)
            .ShouldBe((0, 7, 1));
        result.Rows.Single().MixedEvents.ShouldBeNull();
        result.Rows.Single().SampleCoverage.ShouldBe(UsageSampleCoverage.Complete);
        Encoding.UTF8.GetString(result.RetainedContent).ShouldNotContain("adele@contoso.example");
        var reread = ApplicationUsageReport.Convert(result.RetainedContent, context);
        reread.Rows.Single().SampleCoverage.ShouldBe(UsageSampleCoverage.NotCollected);
        reread.Rows.Single().FailedEvents.ShouldBe(7);
    }

    [Fact]
    public void EmptyExportsAreValidButMetadataConflictsAndUnattestedScopeAreNot()
    {
        var context = Legacy with { Format = ApplicationUsageFormat.SigninV2 };
        var empty = ApplicationUsageReport.Convert(Encoding.UTF8.GetBytes(V2Header + "\r\n"), context);
        empty.Rows.ShouldBeEmpty();
        empty.Diagnostics.DataRows.ShouldBe(0);
        Should.Throw<ContractException>(() => ApplicationUsageReport.Convert(
            Csv(V2Header, V2Row("1", "0", "0", "0", "0", "NotCollected", "")),
            context with { TenantId = Guid.NewGuid() })).Code.ShouldBe("UsageContextMismatch");
        Should.Throw<ContractException>(() => ApplicationUsageReport.Convert(
            Encoding.UTF8.GetBytes(LegacyHeader), Legacy with { ScopeAttested = false })).Code.ShouldBe("UsageInvalidContext");
    }

    [Theory]
    [InlineData("-1", "", "")]
    [InlineData("9223372036854775808", "", "")]
    [InlineData("1", "2025-12-31T23:59:59Z", "")]
    [InlineData("1", "", "not-json")]
    [InlineData("1", "", "[{\"UPN\":\"one@contoso.example\"},{\"UPN\":\"two@contoso.example\"},{\"UPN\":\"three@contoso.example\"}]")]
    public void InvalidCountsDatesAndUserSamplesAreRejectedWithoutLeakingValues(string count, string first, string detail)
    {
        var csv = Csv(LegacyHeader, ["App", Application, count, "1", first, "", detail, ""]);
        var result = ApplicationUsageReport.Convert(csv, Legacy);
        result.Diagnostics.RejectedRows.ShouldBe(1);
        result.Rows.ShouldBeEmpty();
        JsonSerializer.Serialize(result.Diagnostics).ShouldNotContain("contoso.example");
        Encoding.UTF8.GetString(result.RetainedContent).ShouldNotContain("contoso.example");
    }

    [Fact]
    public void MissingIdentifiersRemainUnresolvedAndMissingCountsAreNotConvertedToZero()
    {
        var result = ApplicationUsageReport.Convert(Csv(LegacyHeader, ["App", "", "", "", "", "", "", ""]), Legacy);
        var row = result.Rows.Single();
        row.AppId.ShouldBeNull();
        row.MixedEvents.ShouldBeNull();
        row.IdentifiableUsers.ShouldBeNull();
    }

    private static string[] V2Row(string successful, string failed, string unknown, string users, string unidentified,
        string status, string details) =>
    [
        ApplicationUsageReport.QueryVersion, Tenant, "2026-01-01T00:00:00Z", "2026-02-01T00:00:00Z",
        "2026-02-02T00:00:00Z", "contoso.example", "[]", "2", Application, "App",
        successful, failed, unknown, users, unidentified, "2026-01-02T00:00:00Z", "2026-01-03T00:00:00Z", status, details
    ];

    private static byte[] Csv(string header, params string[][] rows) =>
        Encoding.UTF8.GetBytes(header + "\r\n" + string.Join("", rows.Select(row =>
            string.Join(",", row.Select(value => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"")) + "\r\n")));
}
