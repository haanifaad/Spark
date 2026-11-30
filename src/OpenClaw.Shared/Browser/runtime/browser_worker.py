"""
SPARK Real Browser Automation Worker (Playwright Chromium IPC)
==============================================================
Maintains a real Playwright Chromium browser instance controlled via JSON lines
over stdin/stdout. Supports navigation, DOM text/link extraction, element clicking,
form filling, scrolling, and real PNG screenshot capture.
"""
from __future__ import annotations

import base64
import json
import sys
import traceback
from typing import Any, Dict, Optional

from playwright.sync_api import sync_playwright, Browser, BrowserContext, Page


class BrowserSessionHost:
    def __init__(self) -> None:
        self._pw = None
        self._browser: Optional[Browser] = None
        self._context: Optional[BrowserContext] = None
        self._page: Optional[Page] = None
        self._headless: bool = True

    def ensure_page(self, headless: bool = True) -> Page:
        if self._page is not None and not self._page.is_closed():
            return self._page
        if self._pw is None:
            self._pw = sync_playwright().start()
        if self._browser is None or not self._browser.is_connected():
            self._headless = headless
            self._browser = self._pw.chromium.launch(headless=headless)
        if self._context is None:
            self._context = self._browser.new_context(
                viewport={"width": 1280, "height": 800},
                user_agent=(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
                    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36"
                ),
            )
        self._page = self._context.new_page()
        return self._page

    def _capture_snapshot(self, page: Page, include_screenshot: bool = True) -> Dict[str, Any]:
        title = ""
        try:
            title = page.title() or ""
        except Exception:
            pass

        text_preview = ""
        try:
            text_preview = page.evaluate("() => (document.body && document.body.innerText) ? document.body.innerText.slice(0, 4000) : ''") or ""
        except Exception:
            pass

        links = []
        try:
            links = page.evaluate(
                """() => Array.from(document.querySelectorAll('a[href]')).slice(0, 25).map(a => ({
                    text: (a.innerText || '').trim().slice(0, 80),
                    href: a.href
                }))"""
            ) or []
        except Exception:
            pass

        inputs = []
        try:
            inputs = page.evaluate(
                """() => Array.from(document.querySelectorAll('input, textarea, select, button')).slice(0, 30).map(el => ({
                    tag: el.tagName.toLowerCase(),
                    type: el.getAttribute('type') || '',
                    name: el.getAttribute('name') || '',
                    id: el.id || '',
                    placeholder: el.getAttribute('placeholder') || '',
                    text: (el.innerText || el.value || '').trim().slice(0, 60)
                }))"""
            ) or []
        except Exception:
            pass

        shot_b64 = None
        if include_screenshot:
            try:
                png_bytes = page.screenshot(type="png", full_page=False)
                shot_b64 = base64.b64encode(png_bytes).decode("ascii")
            except Exception:
                shot_b64 = None

        return {
            "url": page.url,
            "title": title,
            "textPreview": text_preview,
            "links": links,
            "inputs": inputs,
            "screenshotBase64": shot_b64,
        }

    def handle(self, req: Dict[str, Any]) -> Dict[str, Any]:
        cmd = (req.get("command") or "").lower()
        params = req.get("params") or {}

        if cmd == "ping":
            return {"success": True, "result": "pong"}

        if cmd == "navigate":
            url = params.get("url", "")
            headless = bool(params.get("headless", True))
            if not url:
                return {"success": False, "error": "URL is required."}
            page = self.ensure_page(headless=headless)
            resp = page.goto(url, wait_until="domcontentloaded", timeout=30000)
            snap = self._capture_snapshot(page, include_screenshot=bool(params.get("screenshot", True)))
            snap["statusCode"] = resp.status if resp else 200
            return {"success": True, "snapshot": snap}

        if cmd == "fill":
            selector = params.get("selector") or ""
            label = params.get("field") or ""
            value = params.get("value") or ""
            page = self.ensure_page()
            filled = False
            if selector:
                page.locator(selector).first.fill(value, timeout=8000)
                filled = True
            elif label:
                # Try label, placeholder, name, or aria-label match
                for loc in (
                    page.get_by_label(label, exact=False),
                    page.get_by_placeholder(label, exact=False),
                    page.locator(f'input[name*="{label}" i], textarea[name*="{label}" i]'),
                ):
                    try:
                        if loc.count() > 0:
                            loc.first.fill(value, timeout=5000)
                            filled = True
                            break
                    except Exception:
                        continue
            if not filled:
                return {"success": False, "error": f"Could not locate field matching '{selector or label}' on {page.url}"}
            snap = self._capture_snapshot(page, include_screenshot=True)
            return {"success": True, "snapshot": snap}

        if cmd == "click":
            selector = params.get("selector") or ""
            text = params.get("text") or ""
            page = self.ensure_page()
            clicked = False
            if selector:
                page.locator(selector).first.click(timeout=8000)
                clicked = True
            elif text:
                for loc in (
                    page.get_by_role("button", name=text, exact=False),
                    page.get_by_role("link", name=text, exact=False),
                    page.get_by_text(text, exact=False),
                ):
                    try:
                        if loc.count() > 0:
                            loc.first.click(timeout=5000)
                            clicked = True
                            break
                    except Exception:
                        continue
            if not clicked:
                return {"success": False, "error": f"Could not locate clickable target '{selector or text}'"}
            try:
                page.wait_for_load_state("domcontentloaded", timeout=5000)
            except Exception:
                pass
            snap = self._capture_snapshot(page, include_screenshot=True)
            return {"success": True, "snapshot": snap}

        if cmd == "scroll":
            delta_y = int(params.get("deltaY", 500))
            page = self.ensure_page()
            page.mouse.wheel(0, delta_y)
            snap = self._capture_snapshot(page, include_screenshot=True)
            return {"success": True, "snapshot": snap}

        if cmd == "snapshot":
            if self._page is None or self._page.is_closed():
                return {
                    "success": True,
                    "snapshot": {
                        "url": "about:blank",
                        "title": "New Tab",
                        "textPreview": "",
                        "links": [],
                        "inputs": [],
                        "screenshotBase64": None,
                    },
                }
            snap = self._capture_snapshot(self._page, include_screenshot=True)
            return {"success": True, "snapshot": snap}

        if cmd == "close":
            self.close()
            return {"success": True}

        return {"success": False, "error": f"Unknown command '{cmd}'"}

    def close(self) -> None:
        try:
            if self._context is not None:
                self._context.close()
        except Exception:
            pass
        try:
            if self._browser is not None:
                self._browser.close()
        except Exception:
            pass
        try:
            if self._pw is not None:
                self._pw.stop()
        except Exception:
            pass
        self._page = None
        self._context = None
        self._browser = None
        self._pw = None


def main() -> None:
    host = BrowserSessionHost()
    try:
        for line in sys.stdin:
            line = line.strip()
            if not line:
                continue
            try:
                req = json.loads(line)
                resp = host.handle(req)
            except Exception as exc:
                resp = {"success": False, "error": str(exc), "traceback": traceback.format_exc()}
            sys.stdout.write(json.dumps(resp) + "\n")
            sys.stdout.flush()
    finally:
        host.close()


if __name__ == "__main__":
    main()
