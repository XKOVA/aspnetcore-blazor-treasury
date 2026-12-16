using XKOVA.Browser;
namespace Treasury.Domain;

public sealed record Command(string Action, string Version, string? Actor = null, string? Amount = null, string? Target = null, string? Reference = null, string? Digest = null, string? Nonce = null, string? Detail = null, string? HostedId = null);
public sealed record Step(string Id, string Text, bool Secondary = false);
public sealed record View(string Version, string? Actor, string Heading, string Amount, string Symbol, string Status,
    string Summary, string Hint, string? Pending, int Nonce, int Approvals, string Owners, string Queue, bool EnterAmount,
    Step[] Actions, string? Receipt);

/// <summary>Fictional role switching exists only in the isolated preview entry point.</summary>
public sealed class PreviewSession(TimeProvider clock)
{
    private readonly object gate = new();
    private readonly Journey demo = new();
    private string? actor;
    private string version = MemberActionReference.Create();
    public View Read() { lock (gate) return demo.View(version, actor); }
    public View Apply(Command input)
    {
        lock (gate)
        {
            if (input.Version != version) throw new WalletError("Refresh to use the current review.");
            if (actor == null && input.Action == "login") actor = Journey.Actors[0];
            else if (actor == null) throw new WalletError("Sign in first.", 401);
            else if (input.Action == "logout") actor = null;
            else if (input.Action == "switch" && Journey.Actors.Contains(input.Actor)) actor = input.Actor;
            else demo.Apply(actor, input, clock.GetUtcNow());
            version = MemberActionReference.Create();
            return Read();
        }
    }
}
