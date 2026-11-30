using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Clarity.Contracts;

public enum ApplicationUsageFormat { Legacy, SigninV2 }
public enum UsageSampleCoverage { NotCollected, Unknown, PossiblyTruncated, Complete, Truncated }

/// <summary>Consultant-declared context; the uploaded CSV cannot authenticate its tenant or prove table coverage.</summary>
public sealed record ApplicationUsageContext(
    ApplicationUsageFormat Format, Guid TenantId, DateTimeOffset WindowStartUtc, DateTimeOffset WindowEndUtc,
    DateTimeOffset ExportedAtUtc, string DomainFilter, IReadOnlyList<Guid> ExcludedOwnerTenantIds,
    int SampleLimit, bool RetainUserDetails, bool ScopeAttested)
{
    public ApplicationUsageContext Normalize()
    {
        var domain = DomainFilter?.Trim().ToLowerInvariant();
        if (!Enum.IsDefined(Format) || TenantId == Guid.Empty || !ScopeAttested
            || WindowStartUtc.Offset != TimeSpan.Zero || WindowEndUtc.Offset != TimeSpan.Zero || ExportedAtUtc.Offset != TimeSpan.Zero
            || WindowStartUtc >= WindowEndUtc || WindowEndUtc > ExportedAtUtc
            || SampleLimit is < 1 or > 1000
            || domain is null || domain.Length > 253 || domain.Length != 0 && !Regex.IsMatch(domain, @"\A[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?\z", RegexOptions.CultureInvariant)
            || ExcludedOwnerTenantIds is null || ExcludedOwnerTenantIds.Count > 100 || ExcludedOwnerTenantIds.Any(id => id == Guid.Empty))
        {
            throw new ContractException("UsageInvalidContext", "context");
        }
        return this with { DomainFilter = domain, ExcludedOwnerTenantIds = ExcludedOwnerTenantIds.Distinct().Order().ToArray() };
    }
}

public sealed record ApplicationUsageUser(string? UserId, string? UserPrincipalName, string? DisplayName);
public sealed record ApplicationUsageObservation(int Line, string? AppId, string? AppDisplayName,
    long? MixedEvents, long? SuccessfulEvents, long? FailedEvents, long? UnknownOutcomeEvents,
    long? IdentifiableUsers, long? UnidentifiedEvents, DateTimeOffset? FirstSeenUtc, DateTimeOffset? LastSeenUtc,
    UsageSampleCoverage SampleCoverage, IReadOnlyList<ApplicationUsageUser> Users);
public sealed record ApplicationUsageDiagnostics(IReadOnlyList<string> RecognizedColumns, int IgnoredColumns,
    int DataRows, int UsableRows, int RejectedRows, IReadOnlyList<ReportRowIssue> Issues, bool IssuesTruncated);
public sealed record ApplicationUsageConversion(ApplicationUsageContext Context, IReadOnlyList<ApplicationUsageObservation> Rows,
    ApplicationUsageDiagnostics Diagnostics, byte[] RetainedContent);

/// <summary>Interprets bounded KQL CSV without persisting user detail unless explicitly requested.</summary>
public static class ApplicationUsageReport
{
    public const string QueryVersion = "2.0.0";
    public static ReportLimits Limits { get; } = new(16 * 1024 * 1024, 150_000, 100, 262_144);
    private static readonly string[] Legacy =
        ["AppDisplayName", "AppId", "NombreConnexions", "UtilisateursUniques", "PremiereConnexion", "DerniereConnexion"];
    private static readonly string[] V2 =
    [
        "QueryVersion", "SourceTenantId", "WindowStartUtc", "WindowEndUtc", "ExportedAtUtc", "DomainFilter",
        "ExcludedOwnerTenantIds", "SampleLimit", "AppId", "AppDisplayName", "SuccessfulSignInEvents", "FailedSignInEvents",
        "UnknownOutcomeEvents", "IdentifiableUsers", "UnidentifiedEvents", "FirstSignInUtc", "LastSignInUtc", "SampleStatus"
    ];

    public static ApplicationUsageConversion Convert(ReadOnlySpan<byte> content, ApplicationUsageContext supplied, ReportLimits? limits = null)
    {
        var context = supplied.Normalize();
        var table = CsvReportReader.Read(content, limits ?? Limits);
        var required = context.Format == ApplicationUsageFormat.Legacy ? Legacy : V2;
        var index = table.Headers.Select((header, position) => (header, position))
            .ToDictionary(x => x.header, x => x.position, StringComparer.OrdinalIgnoreCase);
        var missing = required.Where(column => !index.ContainsKey(column)).ToArray();
        if (missing.Length != 0) { throw new ContractException("ReportMissingColumns", CsvReportReader.FileName, 1, missing); }
        var recognized = required.Where(index.ContainsKey).Concat(index.ContainsKey("DetailUsers") ? ["DetailUsers"] : []).ToArray();
        var issues = new List<ReportRowIssue>();
        var rows = new List<ApplicationUsageObservation>();

        foreach (var row in table.Rows)
        {
            if (row.Fields.Count != table.Headers.Count) { Reject(row.Line, null, "FieldCount"); continue; }
            if (context.Format == ApplicationUsageFormat.SigninV2) { ValidateMetadata(row); }
            var app = Value(row, "AppId");
            string? appId = null;
            if (app.Length != 0)
            {
                if (!Guid.TryParse(app, out var guid) || guid == Guid.Empty) { Reject(row.Line, "AppId", "InvalidIdentifier"); continue; }
                appId = guid.ToString();
            }
            var name = Value(row, "AppDisplayName");
            if (name.Length > 400) { Reject(row.Line, "AppDisplayName", "ValueTooLong"); continue; }
            var countColumns = context.Format == ApplicationUsageFormat.Legacy
                ? new[] { "NombreConnexions", "UtilisateursUniques" }
                : new[] { "SuccessfulSignInEvents", "FailedSignInEvents", "UnknownOutcomeEvents", "IdentifiableUsers", "UnidentifiedEvents" };
            var counts = new long?[countColumns.Length];
            var invalid = false;
            for (var i = 0; i < countColumns.Length; i++)
            {
                var cell = Value(row, countColumns[i]);
                if (cell.Length == 0) { continue; }
                if (!long.TryParse(cell, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                {
                    Reject(row.Line, countColumns[i], "InvalidCount"); invalid = true; break;
                }
                counts[i] = parsed;
            }
            if (invalid) { continue; }
            var firstColumn = context.Format == ApplicationUsageFormat.Legacy ? "PremiereConnexion" : "FirstSignInUtc";
            var lastColumn = context.Format == ApplicationUsageFormat.Legacy ? "DerniereConnexion" : "LastSignInUtc";
            if (!TryTimestamp(Value(row, firstColumn), out var first) || !TryTimestamp(Value(row, lastColumn), out var last)
                || first > last || first < context.WindowStartUtc || last >= context.WindowEndUtc)
            {
                Reject(row.Line, firstColumn, "InvalidObservationWindow"); continue;
            }
            var detail = index.TryGetValue("DetailUsers", out var detailIndex) ? row.Fields[detailIndex].Trim() : "";
            if (!TryUsers(detail, context.SampleLimit, out var users))
            {
                Reject(row.Line, "DetailUsers", "InvalidUserSample"); continue;
            }
            var coverage = context.Format == ApplicationUsageFormat.Legacy
                ? detail.Length == 0 || detail == "null" ? UsageSampleCoverage.NotCollected
                    : users.Count >= context.SampleLimit ? UsageSampleCoverage.PossiblyTruncated : UsageSampleCoverage.Unknown
                : Value(row, "SampleStatus") switch
                {
                    "NotCollected" => UsageSampleCoverage.NotCollected,
                    "Complete" => UsageSampleCoverage.Complete,
                    "Truncated" => UsageSampleCoverage.Truncated,
                    _ => (UsageSampleCoverage)(-1)
                };
            if (!Enum.IsDefined(coverage)
                || context.Format == ApplicationUsageFormat.SigninV2 && !ValidSample(coverage, users.Count, counts[3], context.SampleLimit))
            {
                Reject(row.Line, "SampleStatus", "InvalidUserSample"); continue;
            }
            rows.Add(new(row.Line, appId, name.Length == 0 ? null : name,
                context.Format == ApplicationUsageFormat.Legacy ? counts[0] : null,
                context.Format == ApplicationUsageFormat.SigninV2 ? counts[0] : null,
                context.Format == ApplicationUsageFormat.SigninV2 ? counts[1] : null,
                context.Format == ApplicationUsageFormat.SigninV2 ? counts[2] : null,
                context.Format == ApplicationUsageFormat.Legacy ? counts[1] : counts[3],
                context.Format == ApplicationUsageFormat.SigninV2 ? counts[4] : null,
                first, last, coverage, context.RetainUserDetails ? users : []));
        }

        var diagnostics = new ApplicationUsageDiagnostics(recognized, table.Headers.Count - recognized.Length,
            table.Rows.Count, rows.Count, table.Rows.Count - rows.Count, issues.Take(50).ToArray(), issues.Count > 50);
        var retained = context.RetainUserDetails ? content.ToArray() : WriteAggregate(context, rows);
        return new(context, rows, diagnostics, retained);

        string Value(CsvRow row, string column) => row.Fields[index[column]].Trim();
        void Reject(int line, string? column, string code) => issues.Add(new(line, column, code));
        void ValidateMetadata(CsvRow row)
        {
            bool TimestampMatches(string name, DateTimeOffset expected) =>
                TryTimestamp(Value(row, name), out var value) && value == expected;
            var owners = Value(row, "ExcludedOwnerTenantIds");
            if (Value(row, "QueryVersion") != QueryVersion || !Guid.TryParse(Value(row, "SourceTenantId"), out var tenant) || tenant != context.TenantId
                || !TimestampMatches("WindowStartUtc", context.WindowStartUtc) || !TimestampMatches("WindowEndUtc", context.WindowEndUtc)
                || !TimestampMatches("ExportedAtUtc", context.ExportedAtUtc)
                || !string.Equals(Value(row, "DomainFilter"), context.DomainFilter, StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(Value(row, "SampleLimit"), NumberStyles.None, CultureInfo.InvariantCulture, out var sampleLimit)
                || sampleLimit != context.SampleLimit || !OwnersMatch(owners, context.ExcludedOwnerTenantIds))
            {
                throw new ContractException("UsageContextMismatch", CsvReportReader.FileName, row.Line);
            }
        }
    }

    private static bool ValidSample(UsageSampleCoverage coverage, int count, long? identifiableUsers, int limit) => coverage switch
    {
        UsageSampleCoverage.NotCollected => count == 0,
        UsageSampleCoverage.Complete => identifiableUsers.HasValue && count == identifiableUsers.Value && count <= limit,
        UsageSampleCoverage.Truncated => identifiableUsers > limit && count == limit,
        _ => false
    };

    private static bool OwnersMatch(string value, IReadOnlyList<Guid> expected)
    {
        try
        {
            var values = JsonSerializer.Deserialize<string[]>(value);
            return values is not null && values.All(x => Guid.TryParse(x, out var id) && id != Guid.Empty)
                && values.Select(Guid.Parse).Distinct().Order().SequenceEqual(expected);
        }
        catch (JsonException) { return false; }
    }

    private static bool TryTimestamp(string value, out DateTimeOffset? result)
    {
        result = null;
        if (value.Length == 0) { return true; }
        if (!(value.EndsWith('Z') || Regex.IsMatch(value, @"[+-]\d{2}:\d{2}\z", RegexOptions.CultureInvariant))
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)) { return false; }
        result = timestamp.ToUniversalTime();
        return true;
    }

    private static bool TryUsers(string json, int limit, out IReadOnlyList<ApplicationUsageUser> users)
    {
        users = [];
        if (json.Length == 0 || json == "null") { return true; }
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > limit) { return false; }
            var parsed = new List<ApplicationUsageUser>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { return false; }
                if (!TryUserText(item, ["UserId", "Id"], 100, out var id)
                    || !TryUserText(item, ["UserPrincipalName", "UPN"], 400, out var upn)
                    || !TryUserText(item, ["DisplayName", "UserDisplayName"], 400, out var name)) { return false; }
                if (id is not null && (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)) { return false; }
                if (id is null && upn is null) { return false; }
                parsed.Add(new(id is null ? null : Guid.Parse(id).ToString(), upn?.ToLowerInvariant(), name));
            }
            users = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryUserText(JsonElement item, string[] names, int maxLength, out string? value)
    {
        value = null;
        foreach (var property in item.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) { continue; }
            if (value is not null || property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) { return false; }
            value = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetString()?.Trim();
            if (value is { Length: > 0 } && value.Length > maxLength) { return false; }
            if (value?.Length == 0) { value = null; }
        }
        return true;
    }

    private static byte[] WriteAggregate(ApplicationUsageContext context, IReadOnlyList<ApplicationUsageObservation> rows)
    {
        var headers = context.Format == ApplicationUsageFormat.Legacy ? Legacy : V2;
        var csv = new StringBuilder();
        Write(headers);
        foreach (var row in rows)
        {
            var first = Timestamp(row.FirstSeenUtc);
            var last = Timestamp(row.LastSeenUtc);
            var values = context.Format == ApplicationUsageFormat.Legacy
                ? new[] { row.AppDisplayName, row.AppId, Number(row.MixedEvents), Number(row.IdentifiableUsers), first, last }
                : new[]
                {
                    QueryVersion, context.TenantId.ToString(), Timestamp(context.WindowStartUtc), Timestamp(context.WindowEndUtc),
                    Timestamp(context.ExportedAtUtc), context.DomainFilter,
                    JsonSerializer.Serialize(context.ExcludedOwnerTenantIds.Select(id => id.ToString())), context.SampleLimit.ToString(CultureInfo.InvariantCulture),
                    row.AppId, row.AppDisplayName, Number(row.SuccessfulEvents), Number(row.FailedEvents), Number(row.UnknownOutcomeEvents),
                    Number(row.IdentifiableUsers), Number(row.UnidentifiedEvents), first, last, UsageSampleCoverage.NotCollected.ToString()
                };
            Write(values);
        }
        return Encoding.UTF8.GetBytes(csv.ToString());

        void Write(IEnumerable<string?> values) => csv.AppendJoin(',', values.Select(value =>
            $"\"{(value ?? "").Replace("\"", "\"\"", StringComparison.Ordinal)}\"")).Append("\r\n");
        static string? Number(long? value) => value?.ToString(CultureInfo.InvariantCulture);
        static string? Timestamp(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}
