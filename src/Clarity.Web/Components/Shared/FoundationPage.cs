using System.Data.Common;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Clarity.Web.Components.Shared;

public abstract class FoundationPage : ComponentBase
{
    [Inject] protected ILogger<FoundationPage> Logger { get; set; } = default!;
    [Inject] protected IStringLocalizer<UiStrings> Messages { get; set; } = default!;
    [Inject] private INotificationService Notifications { get; set; } = default!;
    protected string? Error { get; private set; }
    /// <summary>Safe hints attached to a contract error (profile column names, line/column/code triples, conflicting hosts).</summary>
    protected IReadOnlyList<string> ErrorDetails { get; private set; } = [];
    protected bool Busy { get; private set; }

    protected Task NotifySuccessAsync(string message) => Notifications.ShowToastAsync(options =>
    {
        options.Intent = ToastIntent.Success;
        options.Title = message;
        options.ResultTiming = ToastResultTiming.Queued;
        options.Lifetime = TimeSpan.FromSeconds(5);
        options.PauseOnHover = true;
        options.PauseOnWindowBlur = true;
        options.Width = "min(24rem, 90vw)";
    });

    protected async Task RunAsync(Func<Task> action)
    {
        if (Busy) { return; }
        Busy = true;
        Error = null;
        ErrorDetails = [];
        using var activity = Telemetry.Activities.StartActivity("UI operation");
        using var scope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        try
        {
            await action();
        }
        catch (Exception exception) when (exception is AccessDeniedException or FileExpiredException or ArgumentException or ConflictException or DbException or DbUpdateException
            or ClientDeletionBlockedException
            or ContractException or GraphReadException or DiscoveryConfigurationException or Azure.RequestFailedException
            or Azure.Identity.AuthenticationFailedException or IOException or HttpRequestException or OperationCanceledException)
        {
            Logger.LogWarning("UI operation failed with {ErrorType}", exception.GetType().Name);
            if (exception is ContractException { Code: var code } contractError
                && Messages[$"ImportError_{code}"] is { ResourceNotFound: false } specific)
            {
                Error = specific.Value;
                ErrorDetails = contractError.Details;
                return;
            }
            Error = Messages[exception switch
            {
                AccessDeniedException => "Denied",
                FileExpiredException => "FileExpired",
                ArgumentException => "Invalid",
                ConflictException => "Conflict",
                ClientDeletionBlockedException blocked => $"ClientDeletionBlocked_{blocked.Blocker}",
                ContractException contract => contract.Code is "EnvironmentOrScopeMismatch" or "EnvironmentMismatch" or "RequestMismatch" ? "PackageMismatch" : "InvalidPackage",
                GraphReadException => "GraphRemediation",
                DiscoveryConfigurationException => "StorageRequired",
                OperationCanceledException => "OperationInterrupted",
                _ => "Error"
            }];
        }
        finally
        {
            Busy = false;
        }
    }
}
