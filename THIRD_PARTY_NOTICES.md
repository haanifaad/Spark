# Third-Party Software Notices and Licenses

This project incorporates third-party open-source components and architecture patterns under permissive licenses (MIT / Apache 2.0). All legacy copyleft and non-commercial runtimes have been completely purged from the codebase.

Below are the notices, attributions, and license texts applicable to active components:

---

## 1. Rea (Reverse Engineering & Clean-Room Architecture Specification)

- **Original Project:** Rea
- **Copyright:** Copyright (c) 2025-2026 Rea Contributors
- **License:** MIT License
- **Adapted Capabilities:** Binary inspection, .NET assembly reflection, Electron ASAR inspection, Android APK analysis, evidence collection with confidence scoring, and clean-room architecture specification synthesis. Re-implemented natively in C# inside `OpenClaw.Shared.Coding.ReverseEngineering`.

---

## 2. Craft Anything (Autonomous Project Scaffolding & Output Detection)

- **Original Project:** Craft Anything
- **Copyright:** Copyright (c) 2025-2026 Craft Anything Contributors
- **License:** MIT License / Apache License 2.0 (Dual Licensed)
- **Adapted Capabilities:** Natural-language to full working project generation, clean-room scaffolding, output discovery engine (`site_dir` index detection and executable detection), and live preview resolution. Re-implemented natively in C# inside `OpenClaw.Shared.Coding.BuildAnything`.

---

## 3. CLI Anything (Agent-Native CLI Harness Registry & Safety Tiering)

- **Original Project:** CLI Anything
- **Copyright:** Copyright (c) 2025-2026 CLI Anything Contributors
- **License:** Apache License 2.0
- **Adapted Capabilities:** Software CLI harness hub (100+ creative and developer tools), natural language to CLI command translation, 3-tier safety execution guardrails (Tier 1 Read-Only, Tier 2 Safe Modification, Tier 3 Destructive Operation with explicit confirmation), and auditable execution logging. Re-implemented natively in C# inside `OpenClaw.Shared.Coding.CliIntelligence`.

---

## 4. Shannon (Cybersecurity Audit & Vulnerability Assessment Workflow Specification)

- **Original Architecture Reference:** Shannon (Keygraph, Inc.)
- **License of Upstream:** GNU Affero General Public License v3.0 (AGPL-3.0) — *Clean-Room Separation: Zero upstream code or binaries bundled*
- **SPARK Implementation:** 100% clean-room C# (.NET 10) original implementation under MIT License in `OpenClaw.Shared.Coding.CyberSecurity`. Inspired by the 5-phase doctrine (`pre-recon`, `recon`, `vuln-identification`, `exploit-verification`, `reporting`), CWE taxonomy mapping, and SARIF 2.1.0 reporting.

---

## 5. Laya (Non-Autoregressive Decision-Classification Engine)

- **Original Project:** Laya
- **Copyright:** Copyright (c) 2025-2026 Nandha Kishore Mukkunnoth / ConvAI Innovations
- **License:** Apache License, Version 2.0
- **Repository:** https://github.com/NandhaKishorM/laya
- **Adapted Capabilities:** Single-pass non-autoregressive decision classification engine (typed choices, scoring, and binary `noul` evaluations in sub-40ms without text sampling or hallucinations), multilingual zero-shot processing across 100+ languages, confidence gating, abstention, and structured decision routing. Integrated natively into SPARK under `OpenClaw.Shared.DecisionIntelligence`, `SentinelReviewer`, and `DecisionIntelligencePage.xaml` in Settings.
