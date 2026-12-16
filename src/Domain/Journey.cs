using System.Numerics;
namespace Treasury.Domain;

public sealed class Journey
{
    public static readonly string[] Actors = ["Operator", "Owner A", "Owner B", "Viewer"];
    public const string Label = "Team Treasury", Title = "Move Funds With Two Approvals",
        Intro = "Propose a supplier payment, collect both Safe owner signatures and verify settlement.",
        Teaching = "An operator proposes and executes. Owners review and sign the same frozen transfer. A viewer can inspect the queue without spending.",
        DefaultAmount = "125.00";
    private BigInteger balance = Amounts.Units("1000", 6), amount;
    private int nonce = 12;
    private bool blocked;
    private readonly HashSet<string> owners = [];
    private string state = "Ready";
    private string? receipt;
    private string Text(BigInteger n) => Amounts.Text(n, 6);
    public View View(string version, string? actor)
    {
        var steps = new List<Step>();
        var open = state is "Proposed" or "Approved" or "Submitted";
        var idle = !open && !blocked;
        if (actor == "Operator")
        {
            if (idle) { steps.Add(new("draft", "Propose Transfer")); steps.Add(new("block", "Simulate Earlier Proposal", true)); }
            if (blocked) steps.Add(new("clear", "Cancel Earlier Proposal"));
            if (state == "Approved" && !blocked) steps.Add(new("execute", "Execute Transfer"));
            if (state == "Proposed" && owners.Count == 0) steps.Add(new("cancel", "Cancel Proposal", true));
        }
        if (actor is "Owner A" or "Owner B" && state == "Proposed" && !owners.Contains(actor!) && !blocked)
            steps.Add(new("sign", "Simulate Owner Signature"));
        if (state == "Submitted") steps.Add(new("read", "Check Settlement"));
        string hint = blocked ? "An earlier proposal reserves this nonce. Resolve it before submitting another transfer." : state switch
        {
            "Proposed" => "Switch to each Safe owner and sign the same recipient and amount.",
            "Approved" => "Both signatures are recorded. The operator can execute.",
            "Submitted" => "Execution acknowledged. Check the confirmed balance before treating the payment as settled.",
            _ => "The operator can draft a transfer to the approved supplier."
        };
        return new(version, actor, "Operating Treasury", Text(balance), "dUSDC", blocked ? "Nonce Blocked" : state,
            "Avalanche Fuji · Supplier account ending 24B6", hint, open ? $"{Text(amount)} dUSDC to Supplier · 24B6" : null, nonce, owners.Count,
            owners.Count == 0 ? "None" : string.Join(", ", owners), blocked ? $"Earlier proposal at nonce {nonce}. No new transfer can execute." : open ? $"{state} · nonce {nonce}" : "No waiting proposals.",
            idle && actor == "Operator", steps.ToArray(), receipt);
    }
    public void Apply(string actor, Command input, DateTimeOffset now)
    {
        if (!View("", actor).Actions.Any(a => a.Id == input.Action)) throw new WalletError("This role cannot perform that action on the current proposal.", 403);
        switch (input.Action)
        {
            case "block": blocked = true; break;
            case "clear": blocked = false; break;
            case "draft":
                var requested = Amounts.Units(input.Amount, 6);
                if (requested > balance) throw new WalletError("Amount exceeds the available balance.");
                amount = requested; owners.Clear(); receipt = null; state = "Proposed"; break;
            case "cancel": state = "Cancelled"; break;
            case "sign": owners.Add(actor); if (owners.Count == 2) state = "Approved"; break;
            case "execute": state = "Submitted"; break;
            case "read":
                balance -= amount; state = "Confirmed";
                receipt = $"Supplier · 24B6 received {Text(amount)} dUSDC. Nonce {nonce} confirmed at {now:u}.";
                nonce++; break;
        }
    }
}
