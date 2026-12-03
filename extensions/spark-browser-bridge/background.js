// SPARK MV3 Service Worker: connects strictly to local SPARK loopback WebSocket
// and operates ONLY on the explicitly permitted active tab.

let ws = null;
let permittedTabId = null;
let sessionToken = null;
let epochCounter = 0;

const BLOCKED_SENSITIVE_HOSTS = [
  "1password.com",
  "bitwarden.com",
  "lastpass.com",
  "dashlane.com",
  "chase.com",
  "bankofamerica.com",
  "wellsfargo.com"
];

function isBlockedDomain(urlString) {
  try {
    const u = new URL(urlString);
    if (u.protocol !== "http:" && u.protocol !== "https:") return true;
    const host = u.hostname.toLowerCase();
    return BLOCKED_SENSITIVE_HOSTS.some((b) => host === b || host.endsWith("." + b));
  } catch {
    return true;
  }
}

async function connectBridge(port, pairingToken, tabId) {
  if (ws) {
    try { ws.close(); } catch {}
    ws = null;
  }
  permittedTabId = tabId;
  sessionToken = crypto.randomUUID();
  const wsUrl = `ws://127.0.0.1:${port}/`;

  return new Promise((resolve, reject) => {
    const socket = new WebSocket(wsUrl);
    socket.onopen = () => {
      socket.send(JSON.stringify({
        type: "pair_hello",
        extensionId: chrome.runtime.id,
        browserName: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
        pairingToken,
        userActivatedSessionToken: sessionToken,
        tabId
      }));
    };
    socket.onmessage = async (event) => {
      const msg = JSON.parse(event.data);
      if (msg.type === "pair_ack") {
        if (msg.ok) {
          ws = socket;
          resolve({ ok: true, tabId });
        } else {
          socket.close();
          reject(new Error(msg.error || "Pairing rejected"));
        }
        return;
      }

      if (msg.type === "rpc") {
        const result = await handleHostRpc(msg);
        socket.send(JSON.stringify({ type: "rpc_result", id: msg.id, ...result }));
      }
    };
    socket.onerror = () => reject(new Error("Loopback WebSocket connection failed"));
    socket.onclose = () => {
      if (ws === socket) ws = null;
    };
  });
}

async function handleHostRpc(msg) {
  if (permittedTabId === null || msg.tabId !== permittedTabId || msg.userActivatedSessionToken !== sessionToken) {
    return { ok: false, errorCode: "TabPermissionRevoked", error: "Tab permission was revoked or inactive." };
  }

  let tab;
  try {
    tab = await chrome.tabs.get(permittedTabId);
  } catch {
    permittedTabId = null;
    return { ok: false, errorCode: "TabPermissionRevoked", error: "Permitted tab was closed." };
  }

  if (isBlockedDomain(tab.url || "")) {
    return { ok: false, errorCode: "SensitiveDomainBlocked", error: `Domain blocked by safety policy: ${tab.url}` };
  }

  const command = msg.command;
  const params = msg.params || {};

  if (command === "snapshot_ax") {
    epochCounter++;
    const injected = await chrome.scripting.executeScript({
      target: { tabId: permittedTabId },
      func: () => {
        document.querySelectorAll("[data-spark-ref]").forEach((e) => e.removeAttribute("data-spark-ref"));
        const nodes = Array.from(document.querySelectorAll("a[href],button,input:not([type=hidden]),textarea,select,[role=button]"));
        const refs = [];
        const lines = [];
        let i = 1;
        for (const el of nodes.slice(0, 100)) {
          const rect = el.getBoundingClientRect();
          if (rect.width <= 0 || rect.height <= 0) continue;
          const refId = `@e${i++}`;
          el.setAttribute("data-spark-ref", refId);
          const tag = el.tagName.toLowerCase();
          const role = el.getAttribute("role") || (tag === "a" ? "link" : tag === "button" ? "button" : "textbox");
          const name = (el.getAttribute("aria-label") || el.getAttribute("placeholder") || el.innerText || el.name || tag).trim().slice(0, 80);
          const isPassword = tag === "input" && (el.type || "").toLowerCase() === "password";
          refs.push({
            refId,
            role,
            name,
            isPassword,
            x: rect.left + rect.width / 2,
            y: rect.top + rect.height / 2,
            width: rect.width,
            height: rect.height
          });
          lines.push(`${refId} [${role}] "${name}"`);
        }
        return { url: location.href, title: document.title, refs, compactMarkdownTree: lines.join("\n") };
      }
    });
    const payload = injected[0]?.result || { url: tab.url, title: tab.title, refs: [], compactMarkdownTree: "" };
    return { ok: true, snapshot: { contextId: `tab_${permittedTabId}`, epoch: epochCounter, ...payload } };
  }

  if (command === "click_ref" || command === "fill_ref") {
    if (params.expectedEpoch !== epochCounter) {
      return { ok: false, errorCode: "StaleElementRef", error: `Expected epoch ${params.expectedEpoch} != current ${epochCounter}` };
    }
    epochCounter++;
    await chrome.scripting.executeScript({
      target: { tabId: permittedTabId },
      args: [command, params.refId, params.value || ""],
      func: (cmd, refId, val) => {
        const el = document.querySelector(`[data-spark-ref="${refId}"]`);
        if (!el) throw new Error(`Element ${refId} not found`);
        if (cmd === "click_ref") {
          el.click();
        } else {
          el.focus();
          el.value = val;
          el.dispatchEvent(new Event("input", { bubbles: true }));
          el.dispatchEvent(new Event("change", { bubbles: true }));
        }
      }
    });
    return { ok: true, snapshot: { contextId: `tab_${permittedTabId}`, epoch: epochCounter, url: tab.url, title: tab.title, refs: [], compactMarkdownTree: "" } };
  }

  if (command === "scroll") {
    await chrome.scripting.executeScript({
      target: { tabId: permittedTabId },
      args: [Number(params.deltaY || 400)],
      func: (dy) => window.scrollBy(0, dy)
    });
    return { ok: true };
  }

  return { ok: false, errorCode: "UnsupportedCommand", error: `Unknown command ${command}` };
}

chrome.tabs.onRemoved.addListener((closedTabId) => {
  if (closedTabId === permittedTabId) {
    permittedTabId = null;
    sessionToken = null;
    if (ws) { try { ws.close(); } catch {} ws = null; }
  }
});

chrome.runtime.onMessage.addListener((req, _sender, sendResponse) => {
  if (req.type === "pair_tab") {
    connectBridge(req.port || 18792, req.pairingToken, req.tabId)
      .then((res) => sendResponse(res))
      .catch((err) => sendResponse({ ok: false, error: err.message }));
    return true;
  }
  if (req.type === "revoke_tab") {
    permittedTabId = null;
    sessionToken = null;
    if (ws) { try { ws.close(); } catch {} ws = null; }
    sendResponse({ ok: true });
    return false;
  }
  if (req.type === "status") {
    sendResponse({ connected: !!ws, permittedTabId });
    return false;
  }
  return false;
});
