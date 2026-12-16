using Treasury.Domain;
var count = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS " + name); count++; }
void Refuse(Action action, string reason) { try { action(); } catch (WalletError) { Check(true, reason); return; } throw new Exception(reason); }
var app = new PreviewSession(TimeProvider.System);
View Send(string action, string? actor = null, string? amount = null) => app.Apply(new(action, app.Read().Version, actor, amount));
Send("login"); Send("block");
Refuse(() => Send("draft", amount: "12"), "earlier nonce holds draft");
Send("clear");
Refuse(() => Send("draft", amount: "5000"), "balance limit");
var draft = Send("draft", amount: "125.000000000000000000");
Refuse(() => Send("sign"), "operator cannot sign");
Send("switch", "Owner A"); Send("sign");
Refuse(() => Send("sign"), "duplicate signature");
Send("switch", "Operator");
Refuse(() => Send("execute"), "quorum required");
Refuse(() => app.Apply(new("cancel", draft.Version)), "stale version");
Send("switch", "Viewer"); Refuse(() => Send("sign"), "viewer cannot approve");
Send("switch", "Owner B"); Check(Send("sign").Approvals == 2, "independent owners");
Refuse(() => Send("execute"), "owner cannot execute");
Send("switch", "Operator"); Check(Send("execute").Receipt == null, "submitted not settled");
Refuse(() => Send("execute"), "execute once");
var paid = Send("read"); Check(paid.Amount == "875" && paid.Receipt != null && paid.Nonce == 13, "exact confirmed debit and nonce");
SafeTests.Run(Check);
await ProviderTests.Run(Check);
await EventTests.Run(Check);
if (Environment.GetEnvironmentVariable("TREASURY_TEST_SQLSERVER") is { Length: > 0 } database) await SqlServer.Run(database, Check);
Console.WriteLine($"{count} checks passed");
