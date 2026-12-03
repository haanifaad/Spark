# SPARK Opt-In MV3 Browser Extension Bridge

Connects a **single explicitly permitted active tab** in Microsoft Edge or Google Chrome to your local SPARK desktop instance over `ws://127.0.0.1:<port>` with cryptographic Pairing Token authentication and Extension Origin verification.

- **Zero cookie scraping**: Never reads Chrome/Edge `Cookies` or `Login Data` SQLite databases.
- **Explicit activeTab consent**: Broad `<all_urls>` is not requested; the bridge only executes on the active tab after you click **Permit Current Tab** in the popup.

## Sideload Instructions (Unpacked Extension)
1. Open `edge://extensions` (or `chrome://extensions`).
2. Enable **Developer mode**.
3. Click **Load unpacked** and select `extensions/spark-browser-bridge`.
4. Copy the Extension ID shown and paste your Pairing Token from SPARK Settings -> Connections.
5. Navigate to your desired tab and click **Permit Current Tab** (click **Revoke Tab Access** anytime to sever control immediately).
