document.addEventListener("DOMContentLoaded", async () => {
  const portEl = document.getElementById("port");
  const tokenEl = document.getElementById("token");
  const statusEl = document.getElementById("status");

  const stored = await chrome.storage.local.get(["port", "pairingToken"]);
  if (stored.port) portEl.value = stored.port;
  if (stored.pairingToken) tokenEl.value = stored.pairingToken;

  chrome.runtime.sendMessage({ type: "status" }, (res) => {
    if (res?.connected) {
      statusEl.textContent = `Connected (Permitted Tab ID: ${res.permittedTabId})`;
    }
  });

  document.getElementById("btnPermit").addEventListener("click", async () => {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (!tab?.id) return;
    const port = Number(portEl.value || 18792);
    const pairingToken = tokenEl.value.trim();
    await chrome.storage.local.set({ port, pairingToken });

    chrome.runtime.sendMessage({ type: "pair_tab", port, pairingToken, tabId: tab.id }, (res) => {
      statusEl.textContent = res?.ok
        ? `Paired to Tab #${tab.id}: ${tab.title}`
        : `Failed: ${res?.error || "Unknown error"}`;
    });
  });

  document.getElementById("btnRevoke").addEventListener("click", () => {
    chrome.runtime.sendMessage({ type: "revoke_tab" }, () => {
      statusEl.textContent = "Tab access revoked.";
    });
  });
});
