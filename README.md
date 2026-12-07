# UR Residential Selector

Automated residential IP screening tool for URnetwork on Windows (English localization of `UR家宽优选`).

URnetwork is a P2P residential proxy network where exit IPs come from home broadband shared by users. Free accounts can create proxies, but much of the pool consists of datacenter IPs or dead nodes. Manually creating proxies, testing exit IPs, checking ISPs and fraud scores, and deleting rejects is tedious. This tool automates the entire pipeline according to your target region, ISP, and IP quality criteria, and exports ready-to-use configurations for common proxy clients.

> This project is not affiliated with URnetwork.

---

## Two Editions

| Edition | Files | Description |
|---|---|---|
| Desktop App (Recommended) | `UR-Residential-Selector.exe` (build from source or Releases) | Full-featured single-file portable GUI app |
| PowerShell Script | `ur-gacha.ps1` + `ur-gacha.bat` | Interactive CLI menu via `ur-gacha.bat`, lighter feature set |

---

## Desktop App Features

- **Accounts**: Add accounts via `ur.io` auth code or API Key; supports **parallel screening across multiple accounts**, each with independent proxy slots and creation rate limits sharing a single candidate queue. Automatically detects Free vs. Pro limits.
- **Regions & ISPs**: Live country list from URnetwork; built-in presets for major residential ISPs across 23 countries with recommendations; optional state/region filter; prioritizes ISP coverage states for US presets.
- **IP Reputation Sites (Multi-select)**:
  - `ip-api.com` (base, required): ISP, ASN, and datacenter detection
  - `IPPure` (recommended): fraud score, residential flag, native vs. broadcast (queried through the proxy)
  - `Scamalytics` (recommended): fraud score, 5 blacklists, proxy/datacenter flags
  - `ping0.cc`: IP type, risk score, native status, shared users (often triggers CAPTCHA; auto-skipped when blocked)
  - `proxycheck.io`: proxy detection, IP type, risk score (~100 free lookups/day)
- **IP Quality Filters**: Residential only, Native IP, Clean blacklists, Not flagged as proxy, 5 risk-score tiers, and max latency cap.
- **Screening Workflow**: Pinned ISP mode binds one provider at a time (fixed exit IP), running exit probe -> ISP check -> stability test -> reputation sites, then waits a confirmation delay to verify the exit IP stays unchanged.
- **Smart Pre-filtering**: Skips providers with failed reputation checks and deprioritizes clustered sequential IDs (bulk farms); optional **Skip Used** skips previously tested providers (uncheck to re-test everything, including deleted IPs).
- **Pause & Resume**: Pauses when slots fill up, letting you choose **Use & Stop** or **Discard & Continue**; fills all slots when multiple slots are available, or lets you stop early and keep current matches.
- **Result Report**: Clean IP quality card with trust gauge, IP attributes, ASN/ISP details, per-site breakdown, and 15 copyable export formats (`host:port:user:pass`, HTTP URL, v2rayN, Clash/Mihomo, Clash Party Override, sing-box, Surge, Loon, Quantumult X, Xray, curl, etc.).
- **One-Click Client Import**: URL scheme launch for Clash Party, Clash Verge Rev, FlClash, Clash for Windows, Hiddify, and Karing; universal **Copy Subscription URL**; v2rayN clipboard link; Clash Party YAML Override (preserves your existing subscription and routes only chosen domains through the residential IP).
- **My Proxies**: Inspect proxies across all accounts, run **Check Exit** (also resets the 30-day inactivity timer), inspect saved parameters, delete proxies, or re-pin by Provider ID.
- **Extras**: Light/dark themes, filterable live logs, and auto-saved `.txt` / `.yaml` / v2rayN export files.

---

## Requirements

- Windows 10 / 11
- .NET Framework 4.8 (built into Windows)
- Microsoft Edge (built into Windows; used in `--app` mode for the UI window)

---

## Quick Start (Desktop App)

1. Build `UR-Residential-Selector.exe` (or download from Releases) and double-click to run. If Windows SmartScreen warns about an unsigned app, click **More info -> Run anyway**.
2. **Step 1 — Accounts**: Click **Open ur.io Settings**, generate an auth code (valid for 5 minutes), paste it, and click **Authorize** (or add an existing API Key). Add more accounts for parallel screening.
3. **Steps 2–5**: Select country/region, ISP(s), IP check sites (recommended: **IPPure + Scamalytics**), and quality rules.
4. **Step 6 — Run Mode**: Keep **Pinned ISP** for most use cases.
5. Click **Start Screening**. Watch progress in the log panel; qualified proxies appear in the results panel.
6. Use **One-Click Import** or copy the parameter format required by your client.

If direct access to `api.bringyour.com` is blocked, set a local proxy (e.g., `127.0.0.1:7890`) in **Settings**.

---

## Data & Privacy

| Data | Location | Notes |
|---|---|---|
| Account API Keys | `%LOCALAPPDATA%\URGacha\accounts.json` | Encrypted with Windows DPAPI (current Windows user only) |
| Script-compatible Key | `%USERPROFILE%\.ur-gacha\api_key.txt` | First account's key (plaintext), shared with `ur-gacha.ps1` |
| Results, settings, cache | `%LOCALAPPDATA%\URGacha\` | Local history and provider cache |
| Exported result files | `UR-Residential-Results\` next to the `.exe` | **Contains proxy tokens — do not share publicly** |

- Accounts are displayed as `Account 1 / Account 2` with masked labels (e.g., `sa******`).
- Proxy tokens are masked in the UI by default and copied in full when clicked.
- The local HTTP server binds only to `127.0.0.1`, validates the `Host` header, and requires a random per-launch API secret.

---

## Building from Source

Only the built-in Windows .NET Framework compiler (`csc.exe`) is required — no extra SDKs needed:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File exe-src\build.ps1
```

Outputs `UR-Residential-Selector.exe` in the repository root.

### Font Subsets (Optional)

UI fonts are embedded Resource Han Rounded subsets (`exe-src\font-n.woff2`, `font-m.woff2`) containing ASCII and glyphs used in the UI. If you add new non-ASCII characters, rebuild the subsets before compiling:

```powershell
# Requires Python + fonttools + brotli, plus extracted Resource Han Rounded CN fonts (RHR-CN-*.7z)
powershell -NoProfile -ExecutionPolicy Bypass -File exe-src\make-fonts.ps1 -Python <path-to-python.exe> -FontDir <font-dir>
```

Compiling without regenerating subsets still works; any missing glyphs fall back to system fonts (`Segoe UI`).

---

## Project Structure

```
├── README.md
├── ur-gacha.ps1 / ur-gacha.bat     PowerShell script edition
└── exe-src/                        Desktop app source
    ├── Program.cs                  Entry point, local HTTP server, API routes, Edge app window
    ├── Engine.cs                   Multi-account engine (coordinator + per-account workers), My Proxies
    ├── Net.cs                      HTTP client, custom CONNECT exit probe, URnetwork API, check sites
    ├── Util.cs                     JSON helpers, settings, provider cache, result store, exporters
    ├── index.html                  Single-file web UI (embedded resource)
    ├── build.ps1                   Build script (with icon generator)
    ├── make-fonts.ps1              Font subset generator
    ├── icon.png / app.ico          App icons
    ├── font-n.woff2 / font-m.woff2 Embedded font subsets
    ├── FONT-LICENSE-OFL.txt        Font license
    └── test/SelfTest.cs            Read-only self-test utility
```

### Technical Notes

- C# 5 / .NET Framework 4.8 compiled with built-in `csc.exe` (~500 KB single executable).
- Embedded single-file HTML UI served over local HTTP and opened in Edge `--app` mode; closing the window automatically cleans up unconfirmed proxies and exits.
- Custom HTTP `CONNECT` tunnel with preemptive `Proxy-Authorization` for accurate latency measurement.
- URnetwork endpoints used: `/auth/code-login`, `/account/api-key`, `/network/user`, `/network/provider-locations`, `/network/find-providers2`, `/network/auth-client`, `/network/remove-client`, `/network/proxies`.

---

## Known Limitations

- Free accounts allow 1 active proxy and up to 5 creations/minute; Pro accounts allow 20 active proxies and 20 creations/minute.
- Exit IPs are not exclusive: other URnetwork users may use the same residential provider. If a provider goes offline or changes IP, re-pin by Provider ID.
- Proxies unused for 30 consecutive days are permanently deactivated by URnetwork — periodically run **Check Exit** in **My Proxies**.
- `ping0.cc` frequently triggers CAPTCHA on automated requests and is automatically skipped when blocked.
- **Copy Subscription URL** has been verified with Clash Party; URL-scheme launch may not reach clients running elevated (Administrator / TUN mode) — use **Copy Subscription URL** if one-click launch does nothing.
- Mobile clients cannot use local one-click import (they cannot reach `127.0.0.1` on your PC).

---

## Disclaimer

- Provided for personal and educational use only. Users are responsible for complying with URnetwork's Terms of Service and local laws.
- Combining multiple free accounts may be considered bypassing free-tier limits and could risk account suspension.
- The author assumes no liability for any consequences of using this tool.

---

## Third-Party Licenses

- UI Font: [Resource Han Rounded](https://github.com/CyanoHao/Resource-Han-Rounded), SIL Open Font License 1.1 (see `exe-src/FONT-LICENSE-OFL.txt`). Embedded as a subset in the compiled executable.

## License

TBD (upstream repository does not specify a license yet).
