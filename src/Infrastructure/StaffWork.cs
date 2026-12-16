using System.Text.Json;
using Treasury.Domain;
using XKOVA.SDK;
using XKOVA.SDK.Models;
using XKOVA.SDK.WorkforceBff;
using static XKOVA.SDK.MemberBff.MemberBrowserSecurity;
namespace Treasury.Infrastructure;

public sealed record Work(string Key, Command Input, string Staff, string Session, DateTimeOffset Created, string Phase,
    string? Authorization = null, string? Operation = null, string? ReviewDigest = null, WorkforceActionGrant? Grant = null,
    string? HostedId = null, string? Message = null, string? Resource = null)
{
    public override string ToString() => "Confidential workforce operation";
}
public sealed record StaffView(string Version, string Staff, string[] Roles, string[] Items, string Phase, string? Review,
    string? Message, string? Resource, Step[] Actions);
public sealed record Outcome(string Message, string? Resource = null, WorkforceHostedWalletLaunch? Launch = null);
public sealed record Window(string Version, Work? Work);

/// <summary>Save the exact work and idempotency key before dispatch. Only an explicit continuation
/// from the same staff session may consume its matching action grant.</summary>
public sealed class StaffWork(StaffSettings settings, StaffIdentity login, XKOVAWorkforceBffClient bff, Product product)
{
    private readonly RecordStore<Window> windows = new(settings.Vault, "window", w =>
        w.Work is { Phase: "Unknown" or "Hosted" } ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow.AddDays(7));

    // Called on a read only after matching the authenticated staff and workspace.
    // Preserve receipts and uncertain outcomes, never transfer a grant or hosted session.
    internal static Work ForNewSession(Work work, string session)
    {
        var saved = work with { Session = session, Grant = null, Authorization = null };
        if (work.Input.HostedId != null && work.Phase is "Review" or "Proof" or "Authorized")
            return saved with { Phase = "Unknown", Message = "Reconcile the previous hosted result before starting again." };
        return work.Phase switch
        {
            "Hosted" => saved with
            {
                Phase = "Unknown",
                Message = "An earlier session began signing. Reconcile the hosted action before starting again."
            },
            "Proof" or "Authorized" or "Review" => saved with
            {
                Phase = "Review",
                Message = "New session. Review the operation and verify again."
            },
            _ => saved
        };
    }

    public Task Grant(string reference, string sessionId, string key, string authorization, WorkforceActionGrant grant, CancellationToken token) =>
        windows.RunExclusiveAsync(reference, async ct =>
        {
            var saved = await windows.GetAsync(reference, ct);
            if (saved?.Work is not { Phase: "Proof" } work || work.Session != sessionId || work.Key != key || work.Authorization != authorization)
                throw new WalletError("The reviewed work has changed.");
            await windows.ReplaceAsync(reference, new(GenerateOperationAttemptId(), work with { Phase = "Authorized", Grant = grant }), ct);
            return true;
        }, token);

    public Task<(StaffView View, string? Next)> Run(string cookie, string reference, Command? input, HttpResponse response, CancellationToken token) =>
        windows.RunExclusiveAsync<(StaffView, string?)>(reference, async ct =>
        {
            var stored = await windows.GetAsync(reference, ct);
            if (input != null && (stored == null || input.Version != stored.Version)) throw new WalletError("Refresh before continuing.");
            var work = stored?.Work;
            using var bound = await bff.ResolveResourcesAsync(cookie, login.Sessions, settings.Origin, cancellationToken: ct)
                ?? throw new WalletError("Staff session expired.", 401);
            var human = bound.Session.Material.Session;
            if (human.ApplicationId != settings.Application || human.WorkspaceId != settings.Workspace ||
                bound.Session.ApplicationData.Digest == null || human.StaffId != reference || work != null && work.Staff != human.StaffId)
                throw new WalletError("Staff scope mismatch.", 403);
            async Task Save(Work? current)
            {
                var updated = new Window(GenerateOperationAttemptId(), current);
                if (stored == null) await windows.PutAsync(reference, updated, CancellationToken.None);
                else await windows.ReplaceAsync(reference, updated, CancellationToken.None);
                stored = updated; work = current;
            }
            string? next = null;
            if (stored == null) await Save(null);
            // A new browser session may see outstanding work. It may never inherit another session's proof.
            if (work != null && work.Session != human.SessionId)
            {
                if (input != null) throw new WalletError("Refresh to load current staff work.");
                await Save(ForNewSession(work, human.SessionId));
            }
            if (input?.Action == "discard" && work?.Phase is "Review" or "Proof" or "Authorized" or "Complete")
                await Save(null);
            else if (input?.Action == "proof" && work?.Phase == "Proof")
                next = await login.BeginAction(response, cookie, bound.Session, work, ct);
            else if (input?.Action == "status" && work?.Phase == "Hosted")
            {
                var result = await bound.Resources.Wallets.HostedStatusAsync(work.HostedId!, ct);
                var status = result?.Status ?? "Unknown";
                if (status == "signed" && work.Input.Action is "sign" or "provision")
                {
                    var continuation = work.Input with { Action = work.Input.Action == "sign" ? "signature" : "register", HostedId = work.HostedId };
                    await Save(new(GenerateOperationAttemptId(), continuation, human.StaffId, human.SessionId, DateTimeOffset.UtcNow, "Review",
                        Message: "Review before recording the hosted result."));
                }
                else await Save(work with { Message = "Hosted status · " + status, Phase = status is "expired" or "cancelled" or "completed" ? "Complete" : "Hosted" });
            }
            else if (input?.Action == "submit" && work?.Phase is "Review" or "Authorized")
            {
                if (work.Created.AddMinutes(10) <= DateTimeOffset.UtcNow) throw new WalletError("Review expired. Start a new review.");
                using var approved = work.Grant == null ? null : await bff.ResolveResourcesAsync(cookie, login.Sessions, settings.Origin, work.Grant, ct);
                if (work.Grant != null && (approved == null || approved.Session.Material.Session.SessionId != human.SessionId)) throw new WalletError("Grant is no longer valid.");
                var active = approved ?? bound;
                var saved = work;
                // A one-action grant belongs only on the reviewed mutation.
                await product.Validate(bound, saved.Input, ct);
                await Save(saved with { Phase = "Unknown", Grant = null, Authorization = null, Message = "Outcome unknown. Reconcile the existing request before another submission." });
                try
                {
                    var result = await product.Send(bound, active, saved.Input, new() { IdempotencyKey = saved.Key }, ct);
                    if (result.Launch != null)
                    {
                        var url = new Uri(result.Launch.LaunchUrl);
                        if (url.GetLeftPart(UriPartial.Authority) != "https://sign.xkova.com" || url.UserInfo != "" ||
                            DateTimeOffset.Parse(result.Launch.ExpiresAt) <= DateTimeOffset.UtcNow) throw new WalletError("Invalid hosted destination.");
                        next = url.AbsoluteUri;
                    }
                    await Save(saved with
                    {
                        Grant = null,
                        Authorization = null,
                        Phase = next == null ? "Complete" : "Hosted",
                        Message = result.Message,
                        Resource = result.Resource,
                        HostedId = result.Launch?.HostedActionId
                    });
                }
                catch (XKOVAApiException e) when (e.IsHumanAuthorizationRequired(out var details))
                {
                    if (!StaffIdentity.IsEntraProof(details.ProofMethod)) throw new WalletError("The required assurance is unavailable.");
                    await Save(saved with
                    {
                        Phase = "Proof",
                        Authorization = details.AuthorizationToken,
                        Operation = details.Operation,
                        ReviewDigest = details.ReviewDigest,
                        Grant = null,
                        Message = "Verify the exact operation before reauthentication."
                    });
                }
                catch (XKOVAApiException e) when (e.IsSafeNonceBlocked(out var detail))
                {
                    await Save(saved with
                    {
                        Phase = "Complete",
                        Grant = null,
                        Message = "Blocked by earlier Safe work · " +
                        string.Join(", ", detail.BlockingTransferIds.Concat(detail.BlockingOperationIds).Take(8))
                    });
                }
            }
            else if (input != null && work == null)
            {
                var exact = await product.Freeze(bound, input, ct);
                await Save(new(GenerateOperationAttemptId(), exact, human.StaffId, human.SessionId, DateTimeOffset.UtcNow, "Review"));
            }
            else if (input != null) throw new WalletError("Check the current work before continuing.");
            var summary = await product.Read(bound, ct);
            Step[] actions = work?.Phase switch
            {
                "Review" or "Authorized" => [new("submit", "Submit Reviewed Action"), new("discard", "Discard Review", true)],
                "Proof" => [new("proof", "Verify With Entra ID"), new("discard", "Discard Review", true)],
                "Hosted" => [new("status", "Check Hosted Status")],
                "Complete" => [new("discard", "Close Review")],
                "Unknown" => [],
                _ => summary.Actions
            };
            return (new(stored!.Version, human.StaffId, human.Roles.ToArray(), summary.Items, work?.Phase ?? "Ready",
                work == null ? null : product.Describe(work.Input), work?.Message, work?.Resource, actions), next);
        }, token);
}
