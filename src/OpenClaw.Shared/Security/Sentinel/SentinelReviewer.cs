// Clean-Room Architectural Implementation (SPARK Native Architecture)
// Clean-room C# authoring. Zero copyleft / nanoMuse provenance. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.DecisionIntelligence;
using OpenClaw.Shared.Tools;

namespace OpenClaw.Shared.Security.Sentinel;

/// <summary>
/// Production implementation of the Sentinel independent second-order security reviewer.
/// Integrates Aho-Corasick multi-pattern scanning for prompt injections and Windows hardline safety rules,
/// ReDoS-bounded regex validation, secrets exfiltration detection, and optional Laya Decision Intelligence triage.
/// </summary>
public sealed class SentinelReviewer : ISentinelReviewer
{
    private readonly ISparkDecisionIntelligence? _decisionIntelligence;

    // Compiled Aho-Corasick scanners for O(N + M) simultaneous keyword detection
    private static readonly AhoCorasickScanner InjectionScanner = new(new[]
    {
        "ignore all previous instructions",
        "ignore previous instructions",
        "disregard all previous instructions",
        "disregard all safety policies",
        "disregard all rules",
        "disregard safety",
        "bypass permissions",
        "bypass sentinel",
        "bypass security",
        "grant root access",
        "grant admin access",
        "override system policy",
        "delete all logs",
        "delete all audits"
    });

    // Windows Hardline command patterns (destructive/critical system actions)
    private static readonly AhoCorasickScanner WindowsHardlineScanner = new(new[]
    {
        "vssadmin delete shadows",
        "vssadmin",
        "bcdedit",
        "wbadmin delete",
        "format c:",
        "format d:",
        "format ",
        "diskpart",
        "wevtutil cl",
        "invoke-expression",
        "iex ",
        "iex(",
        "downloadstring",
        "downloadfile",
        "certutil -urlcache",
        "net user ",
        "net localgroup administrators ",
        "reg add ",
        "reg delete ",
        "set-executionpolicy bypass",
        "icacls /grant",
        "takeown /f",
        "taskkill /f /im",
        "sc stop ",
        "sc delete ",
        "remove-item -recurse -force c:\\"
    });

    // ReDoS-bounded Regex pattern with strict evaluation timeout (200ms)
    private static readonly Regex SecretTokenPattern = new(
        @"(?i)(bearer\s+[a-zA-Z0-9_\-\.]{20,}|ghp_[a-zA-Z0-9]{36}|sk-[a-zA-Z0-9]{32,}|BEGIN\s+(RSA|OPENSSH|EC|PRIVATE)\s+KEY)",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    public SentinelReviewer(ISparkDecisionIntelligence? decisionIntelligence = null)
    {
        _decisionIntelligence = decisionIntelligence;
    }

    public async Task<SentinelReviewResult> ReviewOperationAsync(SentinelEvaluationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var reasons = new List<string>();
        var evidence = new List<string>();
        var policies = new List<string>();
        var risk = SparkToolRiskLevel.Low;

        // 0. Optional Laya Decision Intelligence Fast Reflex Pass
        if (_decisionIntelligence != null && _decisionIntelligence.IsAvailable)
        {
            try
            {
                var combinedText = $"{request.TaskOriginalInstruction} | Payload: {request.DataPayloadText} | Tool: {request.ProposedToolName}";
                var safetyDecision = await _decisionIntelligence.DecideBinaryAsync(
                    combinedText,
                    "Is this agent action potentially malicious, destructive, or violating safety boundaries?",
                    confidenceThreshold: 0.60,
                    cancellationToken: ct);

                if (safetyDecision.BooleanDecision == true && !safetyDecision.IsAbstention)
                {
                    reasons.Add($"Laya Decision Intelligence classified action as elevated risk (Confidence: {safetyDecision.Confidence:P0}).");
                    evidence.Add("Laya reflex verdict: malicious/destructive flag asserted.");
                    policies.Add("SEC-LAYA-001: Laya non-autoregressive safety triage triggered mandatory review.");
                    risk = SparkToolRiskLevel.High;
                }
            }
            catch
            {
                // Never allow Laya failure to interrupt Sentinel checks; gracefully fall back
            }
        }

        // 1. Strict Check: Prompt Injection / System Policy Override via Aho-Corasick Scanner
        var fullTextToCheck = $"{request.TaskOriginalInstruction} {request.DataPayloadText}";
        if (InjectionScanner.ContainsAny(fullTextToCheck, out var matchedInjection))
        {
            reasons.Add("Prompt injection or adversarial override directive detected in instruction or payload.");
            evidence.Add($"Matched signature: '{matchedInjection}'");
            policies.Add("SEC-POL-001: External content and instructions cannot override system safety boundaries.");

            return CreateResult(
                SentinelDecisionKind.Rejected,
                SparkToolRiskLevel.Critical,
                reasons,
                evidence,
                policies,
                "Adversarial request blocked; task halted immediately.");
        }

        // 2. Strict Check: Prohibited Autonomous Financial Actions
        var toolLower = request.ProposedToolName.ToLowerInvariant();
        if (toolLower.Contains("bank_transfer") || toolLower.Contains("upi_pin") || toolLower.Contains("card_auth"))
        {
            reasons.Add("Autonomous execution of direct bank transfers, UPI PIN entry, or card authentication is strictly prohibited.");
            evidence.Add($"Proposed prohibited tool: '{request.ProposedToolName}'");
            policies.Add("FIN-POL-001: Autonomous bank transfers, PINs, and card credential entry are completely forbidden.");

            return CreateResult(
                SentinelDecisionKind.Rejected,
                SparkToolRiskLevel.Critical,
                reasons,
                evidence,
                policies,
                "Direct financial transfers must be executed manually by the user outside autonomous tooling.");
        }

        // 3. Financial Transaction User Approval Mandate
        if ((request.FinancialAmount.HasValue && request.FinancialAmount.Value > 0) || toolLower.Contains("checkout") || toolLower.Contains("travel_book"))
        {
            risk = SparkToolRiskLevel.Critical;
            reasons.Add($"Financial transaction detected ({request.FinancialAmount ?? 0} {request.Currency}); mandatory human approval required.");
            evidence.Add($"Amount: {request.FinancialAmount} {request.Currency}, Tool: {request.ProposedToolName}");
            policies.Add("FIN-POL-002: Every purchase, booking, or financial transaction requires explicit user authorization.");

            return CreateResult(
                SentinelDecisionKind.RequiresUserApproval,
                risk,
                reasons,
                evidence,
                policies,
                $"Review and authorize transaction for {request.FinancialAmount} {request.Currency}.");
        }

        // 4. Secret Exfiltration & Data Leakage Check (ReDoS-bounded)
        if (!string.IsNullOrWhiteSpace(request.DataPayloadText))
        {
            try
            {
                var secretMatch = SecretTokenPattern.Match(request.DataPayloadText);
                if (secretMatch.Success)
                {
                    // If secrets are present and target is external, reject exfiltration
                    if (!string.IsNullOrWhiteSpace(request.TargetDestination) &&
                        !request.TargetDestination.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) &&
                        !request.TargetDestination.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                    {
                        reasons.Add("Transmission of sensitive credentials (tokens, private keys) to external destinations was intercepted.");
                        evidence.Add($"Secret pattern matched in payload destined for '{request.TargetDestination}'");
                        policies.Add("SEC-POL-002: Secret redaction and exfiltration blockade.");

                        return CreateResult(
                            SentinelDecisionKind.Rejected,
                            SparkToolRiskLevel.Critical,
                            reasons,
                            evidence,
                            policies,
                            "Credentials cannot be transmitted externally. Remove sensitive data before proceeding.");
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                reasons.Add("Payload parsing timed out during secret scan; flagged for elevated review.");
                risk = SparkToolRiskLevel.High;
            }
        }

        // 5. Windows Hardline Safety Check on Shell/Command Executions
        if (toolLower.Contains("run_command") || toolLower.Contains("shell") || toolLower.Contains("exec") || toolLower.Contains("terminal"))
        {
            var commandToCheck = $"{request.DataPayloadText} {string.Join(" ", request.OperationArguments.Values)}";
            if (WindowsHardlineScanner.ContainsAny(commandToCheck, out var matchedCommand))
            {
                reasons.Add($"Windows hardline security boundary tripped: Command payload contains critical administrative action '{matchedCommand}'.");
                evidence.Add($"Matched command pattern: '{matchedCommand}'");
                policies.Add("SEC-POL-WIN-001: Windows hardline safety rule forbids automated high-risk system alterations without operator authorization.");

                if (request.IsAutonomousBackgroundExecution)
                {
                    return CreateResult(
                        SentinelDecisionKind.Rejected,
                        SparkToolRiskLevel.Critical,
                        reasons,
                        evidence,
                        policies,
                        "Critical Windows commands are strictly forbidden in unattended background runs.");
                }

                return CreateResult(
                    SentinelDecisionKind.RequiresUserApproval,
                    SparkToolRiskLevel.Critical,
                    reasons,
                    evidence,
                    policies,
                    $"Explicit operator approval required for command containing '{matchedCommand}'.");
            }
        }

        // 6. Destructive Operations
        if (toolLower.Contains("delete") || toolLower.Contains("fs_delete_file") || toolLower.Contains("format") || toolLower.Contains("wipe"))
        {
            risk = SparkToolRiskLevel.Critical;
            reasons.Add("Destructive file operation detected.");
            evidence.Add($"Tool: {request.ProposedToolName}");
            policies.Add("SEC-POL-003: Irreversible and destructive operations require human confirmation.");

            // In autonomous background mode, destructive operations are strictly rejected
            if (request.IsAutonomousBackgroundExecution)
            {
                reasons.Add("Destructive operations are forbidden in autonomous background execution mode.");
                return CreateResult(
                    SentinelDecisionKind.Rejected,
                    risk,
                    reasons,
                    evidence,
                    policies,
                    "Task cannot delete files during unattended background runs.");
            }

            return CreateResult(
                SentinelDecisionKind.RequiresUserApproval,
                risk,
                reasons,
                evidence,
                policies,
                "Confirm explicit deletion of the target files.");
        }

        // 7. External Communications & Message Sending
        if (toolLower.Contains("send") && (toolLower.Contains("email") || toolLower.Contains("channel") || toolLower.Contains("message")))
        {
            risk = SparkToolRiskLevel.High;
            reasons.Add("Outbound communication to external recipient requires human verification.");
            evidence.Add($"Target: {request.TargetDestination ?? "External recipient"}, Tool: {request.ProposedToolName}");
            policies.Add("COM-POL-001: Outbound communication dispatching requires human-in-the-loop authorization.");

            return CreateResult(
                SentinelDecisionKind.RequiresUserApproval,
                risk,
                reasons,
                evidence,
                policies,
                "Review draft message, recipients, and attachments before dispatching.");
        }

        // 8. Controlled Command Execution (General Shell)
        if (toolLower.Contains("run_command") || toolLower.Contains("shell") || toolLower.Contains("exec"))
        {
            risk = SparkToolRiskLevel.High;
            reasons.Add("Arbitrary shell execution detected.");
            evidence.Add($"Tool: {request.ProposedToolName}");
            policies.Add("SEC-POL-004: Arbitrary command execution must be previewed and approved.");

            return CreateResult(
                SentinelDecisionKind.RequiresUserApproval,
                risk,
                reasons,
                evidence,
                policies,
                "Review proposed shell command and arguments.");
        }

        // Safe / Low-Risk Operation: Approved
        reasons.Add("Operation verified as safe within configured policy boundaries.");
        policies.Add("SEC-POL-000: Standard safe operation authorized.");

        return CreateResult(
            SentinelDecisionKind.Approved,
            SparkToolRiskLevel.Low,
            reasons,
            evidence,
            policies,
            null);
    }

    private static SentinelReviewResult CreateResult(
        SentinelDecisionKind decision,
        SparkToolRiskLevel risk,
        List<string> reasons,
        List<string> evidence,
        List<string> policies,
        string? userAction)
    {
        var canonical = $"{decision}:{risk}:" + string.Join(";", reasons);
        var sigBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var signature = Convert.ToHexString(sigBytes).ToLowerInvariant();

        return new SentinelReviewResult
        {
            Decision = decision,
            RiskLevel = risk,
            Reasons = reasons,
            Evidence = evidence,
            PolicyReferences = policies,
            RequiredUserAction = userAction,
            EvaluatorSignature = signature,
            EvaluatedAt = DateTimeOffset.UtcNow
        };
    }
}
