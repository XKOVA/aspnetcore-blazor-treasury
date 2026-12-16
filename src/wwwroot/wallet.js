let csrf;
export async function request(command) {
  const response = await fetch('/wallet', {
    method: command ? 'POST' : 'GET',
    headers: command ? {'Content-Type': 'application/json', 'X-Wallet': '1', 'X-CSRF': csrf} : {'X-Wallet': '1'},
    body: command ? JSON.stringify(command) : undefined,
    credentials: 'same-origin', mode: 'same-origin', redirect: 'error', cache: 'no-store',
    signal: AbortSignal.timeout(60000)
  });
  const result = await response.json();
  if (!response.ok) return {error: result.error || 'Refresh to check the current state.'};
  if (result.next) {
    const target = new URL(result.next);
    if (target.protocol !== 'https:' || target.username || target.password) throw new Error('Invalid destination');
    window.location.assign(target.href);
    return {navigating:true};
  }
  csrf = result.csrf;
  return {view: result.view};
}
export function showReceipt() {document.querySelector('#receipt')?.showModal();}
export function closeReceipt() {document.querySelector('#receipt')?.close();}
