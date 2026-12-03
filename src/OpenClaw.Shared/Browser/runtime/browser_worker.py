"""
SPARK Async Multi-Context Browser Automation Worker (Playwright Chromium IPC)
=============================================================================
Runs async_playwright over newline-delimited JSON stdin/stdout IPC.
Supports isolated BrowserContexts (max 5), deterministic @eN AX element refs
with monotonic DomSnapshotEpoch verification, page.route SSRF/redirect defense,
CDP direct click / insertText typing, MutationObserver DOM settle, and secret
isolation (never logging secret payloads to stdout/stderr).
"""
from __future__ import annotations

import asyncio
import base64
import ipaddress
import json
import os
import shutil
import socket
import sys
import tempfile
import traceback
from dataclasses import dataclass, field
from typing import Any, Dict, List, Optional
from urllib.parse import urlparse

from playwright.async_api import async_playwright, Browser, BrowserContext, Page, Route, Playwright


MAX_CONTEXTS = 5

SETTLE_DOM_JS = """
() => new Promise((resolve) => {
  let timer = null;
  const finish = () => { observer.disconnect(); resolve(true); };
  const observer = new MutationObserver(() => {
    clearTimeout(timer);
    timer = setTimeout(finish, 200);
  });
  if (document.body) {
    observer.observe(document.body, { childList: true, subtree: true, attributes: true });
  }
  timer = setTimeout(finish, 200);
  setTimeout(finish, 1200);
})
"""

EXTRACT_AX_REFS_JS = """
() => {
  const interactiveSelector = [
    'a[href]',
    'button',
    'input:not([type="hidden"])',
    'textarea',
    'select',
    '[role="button"]',
    '[role="link"]',
    '[role="textbox"]',
    '[role="combobox"]',
    '[role="checkbox"]',
    '[role="radio"]',
    '[role="menuitem"]',
    '[role="tab"]',
    '[contenteditable="true"]'
  ].join(',');

  // Clear previous transient attributes
  document.querySelectorAll('[data-spark-ref]').forEach(el => el.removeAttribute('data-spark-ref'));

  const candidates = Array.from(document.querySelectorAll(interactiveSelector));
  const refs = [];
  const lines = [];
  let idx = 1;

  for (const el of candidates) {
    if (refs.length >= 120) break;
    const rect = el.getBoundingClientRect();
    const style = window.getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden') continue;
    if (rect.width <= 0 || rect.height <= 0) continue;

    const tag = el.tagName.toLowerCase();
    const inputType = (el.getAttribute('type') || '').toLowerCase();
    const roleAttr = el.getAttribute('role') || '';
    let role = roleAttr;
    if (!role) {
      if (tag === 'a') role = 'link';
      else if (tag === 'button' || (tag === 'input' && (inputType === 'submit' || inputType === 'button' || inputType === 'reset'))) role = 'button';
      else if (tag === 'select') role = 'combobox';
      else if (tag === 'textarea') role = 'textbox';
      else if (tag === 'input' && inputType === 'checkbox') role = 'checkbox';
      else if (tag === 'input' && inputType === 'radio') role = 'radio';
      else if (tag === 'input') role = 'textbox';
      else role = tag;
    }

    const ariaLabel = el.getAttribute('aria-label') || '';
    let labelText = '';
    if (el.id) {
      const lbl = document.querySelector(`label[for="${CSS.escape(el.id)}"]`);
      if (lbl) labelText = (lbl.innerText || '').trim();
    }
    const name = (
      ariaLabel ||
      labelText ||
      el.getAttribute('placeholder') ||
      el.getAttribute('name') ||
      el.innerText ||
      el.getAttribute('value') ||
      el.id ||
      tag
    ).replace(/\\s+/g, ' ').trim().slice(0, 80);

    const isPassword = (tag === 'input' && inputType === 'password');
    const val = isPassword ? '' : (el.value !== undefined && el.value !== null ? String(el.value).slice(0, 60) : null);

    const refId = `@e${idx++}`;
    el.setAttribute('data-spark-ref', refId);

    const cx = Math.round((rect.left + rect.width / 2) * 100) / 100;
    const cy = Math.round((rect.top + rect.height / 2) * 100) / 100;
    const selectorHint = `[data-spark-ref="${refId}"]`;

    refs.push({
      refId,
      role,
      name,
      value: val,
      selectorHint,
      isPassword,
      x: cx,
      y: cy,
      width: Math.round(rect.width * 100) / 100,
      height: Math.round(rect.height * 100) / 100
    });

    const valNote = isPassword ? ' [password]' : (val ? ` value="${val}"` : '');
    lines.push(`${refId} [${role}] "${name}"${valNote}`);
  }

  const bodyText = (document.body && document.body.innerText) ? document.body.innerText.slice(0, 3000) : '';
  return { refs, compactTree: lines.join('\\n'), textPreview: bodyText };
}
"""


def _is_forbidden_ip_str(ip_str: str, allow_loopback: bool) -> bool:
    try:
        ip = ipaddress.ip_address(ip_str.strip("[]"))
    except ValueError:
        return True
    if getattr(ip, "ipv4_mapped", None) is not None:
        ip = ip.ipv4_mapped  # type: ignore[assignment]
    if allow_loopback and ip.is_loopback:
        return False
    return bool(
        ip.is_loopback
        or ip.is_private
        or ip.is_link_local
        or ip.is_multicast
        or ip.is_reserved
        or ip.is_unspecified
        or ip_str in ("168.63.129.16", "169.254.169.254")
    )


def _check_route_url_allowed(raw_url: str, allow_loopback: bool) -> bool:
    if not raw_url:
        return False
    lower = raw_url.lower()
    if lower.startswith(("about:blank", "data:image/")):
        return True
    if not lower.startswith(("http://", "https://")):
        return False
    parsed = urlparse(raw_url)
    host = (parsed.hostname or "").lower().strip(".")
    if not host:
        return False
    if not allow_loopback and (host == "localhost" or host.endswith(".localhost") or host.endswith(".local") or host.endswith(".internal")):
        return False
    if host in ("169.254.169.254", "168.63.129.16", "metadata.google.internal", "100.100.100.200"):
        return False
    try:
        ipaddress.ip_address(host)
        return not _is_forbidden_ip_str(host, allow_loopback)
    except ValueError:
        pass
    try:
        infos = socket.getaddrinfo(host, None)
        for info in infos:
            addr = info[4][0]
            if _is_forbidden_ip_str(addr, allow_loopback):
                return False
    except Exception:
        return False
    return True


@dataclass
class ManagedContext:
    context_id: str
    context: BrowserContext
    page: Page
    temp_dir: str
    headless: bool = True
    allow_loopback_test: bool = False
    epoch: int = 0
    is_takeover_active: bool = False
    last_snapshot: Optional[Dict[str, Any]] = None
    snapshot_counter: int = 0


class AsyncBrowserSessionHost:
    def __init__(self) -> None:
        self._pw: Optional[Playwright] = None
        self._browsers: Dict[bool, Browser] = {}
        self._contexts: Dict[str, ManagedContext] = {}

    async def _get_browser(self, headless: bool) -> Browser:
        if self._pw is None:
            self._pw = await async_playwright().start()
        existing = self._browsers.get(headless)
        if existing is not None and existing.is_connected():
            return existing
        browser = await self._pw.chromium.launch(headless=headless)
        self._browsers[headless] = browser
        return browser

    async def create_context(self, params: Dict[str, Any]) -> str:
        ctx_id = str(params.get("contextId") or f"ctx_{len(self._contexts) + 1}")
        if ctx_id in self._contexts:
            return ctx_id
        if len(self._contexts) >= MAX_CONTEXTS:
            oldest_key = next(iter(self._contexts))
            await self.close_context(oldest_key)

        headless = bool(params.get("headless", True))
        allow_loopback = bool(params.get("allowLoopbackTestExemption", False))
        vw = int(params.get("viewportWidth", 1280))
        vh = int(params.get("viewportHeight", 800))

        browser = await self._get_browser(headless)
        temp_dir = tempfile.mkdtemp(prefix=f"spark_pw_{ctx_id}_")
        context = await browser.new_context(
            viewport={"width": vw, "height": vh},
            user_agent=(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
                "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36"
            ),
        )
        page = await context.new_page()

        async def _route_guard(route: Route) -> None:
            req_url = route.request.url
            if not _check_route_url_allowed(req_url, allow_loopback):
                await route.abort("blockedbyclient")
                return
            await route.continue_()

        await page.route("**/*", _route_guard)

        self._contexts[ctx_id] = ManagedContext(
            context_id=ctx_id,
            context=context,
            page=page,
            temp_dir=temp_dir,
            headless=headless,
            allow_loopback_test=allow_loopback,
        )
        return ctx_id

    async def _ensure_context(self, context_id: Optional[str], headless: bool = True, allow_loopback: bool = False) -> ManagedContext:
        cid = context_id or "default"
        if cid not in self._contexts:
            await self.create_context({
                "contextId": cid,
                "headless": headless,
                "allowLoopbackTestExemption": allow_loopback,
            })
        return self._contexts[cid]

    async def _capture_ax_snapshot(self, mc: ManagedContext, include_screenshot: bool = True, bump_epoch: bool = True) -> Dict[str, Any]:
        try:
            await mc.page.evaluate(SETTLE_DOM_JS)
        except Exception:
            pass

        if bump_epoch:
            mc.epoch += 1

        title = ""
        try:
            title = await mc.page.title() or ""
        except Exception:
            pass

        ax_data: Dict[str, Any] = {"refs": [], "compactTree": "", "textPreview": ""}
        try:
            ax_data = await mc.page.evaluate(EXTRACT_AX_REFS_JS)
        except Exception:
            pass

        shot_b64 = None
        if include_screenshot:
            try:
                png_bytes = await mc.page.screenshot(type="png", full_page=False)
                shot_b64 = base64.b64encode(png_bytes).decode("ascii")
            except Exception:
                shot_b64 = None

        snap = {
            "contextId": mc.context_id,
            "epoch": mc.epoch,
            "url": mc.page.url,
            "title": title,
            "textPreview": ax_data.get("textPreview", ""),
            "axRefs": ax_data.get("refs", []),
            "compactMarkdownTree": ax_data.get("compactTree", ""),
            "screenshotBase64": shot_b64,
        }
        mc.last_snapshot = snap
        return snap

    async def _find_ref_entry(self, mc: ManagedContext, ref_id: str) -> Optional[Dict[str, Any]]:
        if not mc.last_snapshot:
            return None
        for r in mc.last_snapshot.get("axRefs", []):
            if r.get("refId") == ref_id:
                return r
        return None

    async def handle(self, req: Dict[str, Any]) -> Dict[str, Any]:
        cmd = (req.get("command") or "").lower()
        params = req.get("params") or {}

        if cmd == "ping":
            return {"success": True, "result": "pong"}

        if cmd == "create_context":
            cid = await self.create_context(params)
            return {"success": True, "contextId": cid}

        if cmd == "close_context":
            cid = str(params.get("contextId") or "default")
            await self.close_context(cid)
            return {"success": True}

        if cmd == "navigate":
            cid = params.get("contextId")
            url = params.get("url", "")
            headless = bool(params.get("headless", True))
            allow_loopback = bool(params.get("allowLoopbackTestExemption", False))
            if not url:
                return {"success": False, "error": "URL is required."}
            mc = await self._ensure_context(cid, headless=headless, allow_loopback=allow_loopback)
            if mc.is_takeover_active:
                return {"success": False, "error": "User takeover active."}
            resp = await mc.page.goto(url, wait_until="domcontentloaded", timeout=30000)
            snap = await self._capture_ax_snapshot(mc, include_screenshot=bool(params.get("screenshot", True)))
            snap["statusCode"] = resp.status if resp else 200
            return {"success": True, "snapshot": snap}

        if cmd == "snapshot_ax":
            cid = str(params.get("contextId") or "default")
            if cid not in self._contexts:
                return {
                    "success": True,
                    "snapshot": {
                        "contextId": cid,
                        "epoch": 0,
                        "url": "about:blank",
                        "title": "New Tab",
                        "textPreview": "",
                        "axRefs": [],
                        "compactMarkdownTree": "",
                        "screenshotBase64": None,
                    },
                }
            mc = self._contexts[cid]
            snap = await self._capture_ax_snapshot(mc, include_screenshot=bool(params.get("screenshot", True)), bump_epoch=True)
            return {"success": True, "snapshot": snap}

        if cmd == "ref_action":
            cid = str(params.get("contextId") or "default")
            if cid not in self._contexts:
                return {"success": False, "error": f"Browser context '{cid}' does not exist."}
            mc = self._contexts[cid]
            if mc.is_takeover_active:
                return {"success": False, "error": "User takeover active."}

            expected_epoch = int(params.get("expectedEpoch", -1))
            if expected_epoch != mc.epoch:
                latest = await self._capture_ax_snapshot(mc, include_screenshot=False, bump_epoch=True)
                return {
                    "success": False,
                    "stale": True,
                    "expectedEpoch": expected_epoch,
                    "actualEpoch": mc.epoch,
                    "error": f"Stale element ref epoch {expected_epoch} (current epoch is {latest['epoch']}).",
                    "snapshot": latest,
                }

            action_type = str(params.get("actionType") or "click").lower()
            ref_id = str(params.get("refId") or "")
            value = params.get("value")

            loc = mc.page.locator(f'[data-spark-ref="{ref_id}"]')
            count = await loc.count()
            if count == 0:
                latest = await self._capture_ax_snapshot(mc, include_screenshot=False, bump_epoch=True)
                return {
                    "success": False,
                    "stale": True,
                    "expectedEpoch": expected_epoch,
                    "actualEpoch": mc.epoch,
                    "error": f"Element ref '{ref_id}' detached or not found on page.",
                    "snapshot": latest,
                }

            if action_type == "click":
                ref_meta = await self._find_ref_entry(mc, ref_id)
                if ref_meta and ref_meta.get("x", 0) > 0 and ref_meta.get("y", 0) > 0:
                    # Direct mouse down/up avoids Chromium 5s background-tab move stall
                    cx, cy = float(ref_meta["x"]), float(ref_meta["y"])
                    cdp = await mc.context.new_cdp_session(mc.page)
                    try:
                        await cdp.send("Input.dispatchMouseEvent", {"type": "mousePressed", "x": cx, "y": cy, "button": "left", "clickCount": 1})
                        await cdp.send("Input.dispatchMouseEvent", {"type": "mouseReleased", "x": cx, "y": cy, "button": "left", "clickCount": 1})
                    finally:
                        await cdp.detach()
                else:
                    await loc.first.click(timeout=8000)
                try:
                    await mc.page.wait_for_load_state("domcontentloaded", timeout=3000)
                except Exception:
                    pass
            elif action_type == "fill":
                await loc.first.focus()
                await loc.first.fill("")
                cdp = await mc.context.new_cdp_session(mc.page)
                try:
                    await cdp.send("Input.insertText", {"text": str(value or "")})
                finally:
                    await cdp.detach()
            elif action_type == "hover":
                await loc.first.hover(timeout=5000)
            elif action_type == "select":
                await loc.first.select_option(str(value or ""))
            else:
                return {"success": False, "error": f"Unknown ref action '{action_type}'."}

            snap = await self._capture_ax_snapshot(mc, include_screenshot=True, bump_epoch=True)
            return {"success": True, "snapshot": snap}

        if cmd == "fill_secret":
            cid = str(params.get("contextId") or "default")
            if cid not in self._contexts:
                return {"success": False, "error": f"Browser context '{cid}' does not exist."}
            mc = self._contexts[cid]
            expected_epoch = int(params.get("expectedEpoch", -1))
            if expected_epoch != mc.epoch:
                latest = await self._capture_ax_snapshot(mc, include_screenshot=False, bump_epoch=True)
                return {
                    "success": False,
                    "stale": True,
                    "expectedEpoch": expected_epoch,
                    "actualEpoch": mc.epoch,
                    "error": f"Stale epoch {expected_epoch} during fill_secret.",
                    "snapshot": latest,
                }
            ref_id = str(params.get("refId") or "")
            secret = str(params.get("secretValue") or "")
            loc = mc.page.locator(f'[data-spark-ref="{ref_id}"]')
            if await loc.count() == 0:
                latest = await self._capture_ax_snapshot(mc, include_screenshot=False, bump_epoch=True)
                return {
                    "success": False,
                    "stale": True,
                    "expectedEpoch": expected_epoch,
                    "actualEpoch": mc.epoch,
                    "error": f"Element ref '{ref_id}' detached before secret fill.",
                    "snapshot": latest,
                }
            await loc.first.focus()
            await loc.first.fill("")
            cdp = await mc.context.new_cdp_session(mc.page)
            try:
                await cdp.send("Input.insertText", {"text": secret})
            finally:
                await cdp.detach()
            # Intentionally do NOT return secret value anywhere in snapshot/response
            snap = await self._capture_ax_snapshot(mc, include_screenshot=False, bump_epoch=True)
            return {"success": True, "redacted": True, "snapshot": snap}

        if cmd in ("fill", "click", "scroll"):
            mc = await self._ensure_context(params.get("contextId"))
            if mc.is_takeover_active:
                return {"success": False, "error": "User takeover active."}
            if cmd == "fill":
                selector = params.get("selector") or ""
                label = params.get("field") or ""
                value = params.get("value") or ""
                filled = False
                if selector:
                    await mc.page.locator(selector).first.fill(value, timeout=8000)
                    filled = True
                elif label:
                    for loc in (
                        mc.page.get_by_label(label, exact=False),
                        mc.page.get_by_placeholder(label, exact=False),
                        mc.page.locator(f'input[name*="{label}" i], textarea[name*="{label}" i]'),
                    ):
                        try:
                            if await loc.count() > 0:
                                await loc.first.fill(value, timeout=5000)
                                filled = True
                                break
                        except Exception:
                            continue
                if not filled:
                    return {"success": False, "error": f"Could not locate field '{selector or label}'"}
            elif cmd == "click":
                selector = params.get("selector") or ""
                text = params.get("text") or ""
                clicked = False
                if selector:
                    await mc.page.locator(selector).first.click(timeout=8000)
                    clicked = True
                elif text:
                    for loc in (
                        mc.page.get_by_role("button", name=text, exact=False),
                        mc.page.get_by_role("link", name=text, exact=False),
                        mc.page.get_by_text(text, exact=False),
                    ):
                        try:
                            if await loc.count() > 0:
                                await loc.first.click(timeout=5000)
                                clicked = True
                                break
                        except Exception:
                            continue
                if not clicked:
                    return {"success": False, "error": f"Could not locate target '{selector or text}'"}
            else:
                delta_y = int(params.get("deltaY", 500))
                await mc.page.mouse.wheel(0, delta_y)

            snap = await self._capture_ax_snapshot(mc, include_screenshot=True, bump_epoch=True)
            return {"success": True, "snapshot": snap}

        if cmd == "takeover":
            cid = str(params.get("contextId") or "default")
            active = bool(params.get("active", True))
            mc = await self._ensure_context(cid)
            mc.is_takeover_active = active
            return {
                "success": True,
                "contextId": mc.context_id,
                "isTakeoverActive": mc.is_takeover_active,
                "currentUrl": mc.page.url,
            }

        if cmd == "close":
            await self.close_all()
            return {"success": True}

        return {"success": False, "error": f"Unknown command '{cmd}'"}

    async def close_context(self, context_id: str) -> None:
        mc = self._contexts.pop(context_id, None)
        if mc is None:
            return
        try:
            await mc.context.close()
        except Exception:
            pass
        shutil.rmtree(mc.temp_dir, ignore_errors=True)

    async def close_all(self) -> None:
        for cid in list(self._contexts.keys()):
            await self.close_context(cid)
        for browser in list(self._browsers.values()):
            try:
                await browser.close()
            except Exception:
                pass
        self._browsers.clear()
        if self._pw is not None:
            try:
                await self._pw.stop()
            except Exception:
                pass
            self._pw = None


async def async_main() -> None:
    host = AsyncBrowserSessionHost()
    loop = asyncio.get_running_loop()
    try:
        while True:
            line = await loop.run_in_executor(None, sys.stdin.readline)
            if not line:
                break
            line = line.strip()
            if not line:
                continue
            try:
                req = json.loads(line)
                resp = await host.handle(req)
            except Exception as exc:
                # Never dump raw request secrets on exception
                resp = {"success": False, "error": str(exc), "traceback": traceback.format_exc()}
            sys.stdout.write(json.dumps(resp) + "\n")
            sys.stdout.flush()
    finally:
        await host.close_all()


if __name__ == "__main__":
    asyncio.run(async_main())
