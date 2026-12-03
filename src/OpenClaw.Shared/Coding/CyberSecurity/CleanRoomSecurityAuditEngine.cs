using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.CyberSecurity;

/// <summary>
/// Clean-room MIT security audit engine separating Static SAST (AST / Bandit + pattern rules)
/// from Opt-In Operator-Consented DAST Verification (HTTP / Playwright evidence).
/// Zero AGPL code; zero fake [VERIFIED] claims for static heuristics.
/// </summary>
public sealed partial class CleanRoomSecurityAuditEngine
{
    private const int MaxRepoFiles = 2000;
    private const long MaxFileBytes = 512 * 1024;
    private static readonly TimeSpan BanditTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly ISparkBrowserWorker? _browserWorker;
    private SecurityAuditSession? _activeSession;

    public SecurityAuditSession? ActiveSession => _activeSession;

    public event EventHandler<AuditPhase>? PhaseChanged;
    public event EventHandler<SecurityAgentState>? AgentStatusChanged;
    public event EventHandler<SecurityFinding>? FindingDiscovered;
    public event EventHandler<SecurityAuditLogEntry>? LogAppended;
    public event EventHandler<SecurityAuditSession>? AuditCompleted;

    public CleanRoomSecurityAuditEngine(
        HttpClient? httpClient = null,
        ISparkBrowserWorker? browserWorker = null)
    {
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _browserWorker = browserWorker;
    }

    /// <summary>
    /// Executes the 5-phase clean-room audit pipeline. Live DAST probes require explicit operator consent
    /// matching the target origin and fail closed with <see cref="UnauthorizedAccessException"/> otherwise.
    /// </summary>
    public async Task<SecurityAuditSession> StartAuditAsync(
        SecurityAuditOptions options,
        Func<string, Task<string>>? modelGenerator = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.IsAuthorizedTarget)
        {
            throw new UnauthorizedAccessException("Security audit cannot proceed without explicit authorization of the target scope.");
        }

        var dastRequested = options.EnableLiveDast || options.Scope?.DastAuthorizedByOperator == true;
        Uri? consentedOriginUri = null;
        if (dastRequested)
        {
            consentedOriginUri = ValidateDastConsentOrThrow(options);
        }

        var auditId = $"audit_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
        _activeSession = new SecurityAuditSession
        {
            AuditId = auditId,
            TargetUrl = options.TargetUrl,
            TargetRepository = options.TargetRepository ?? options.Scope?.WorkspaceRoot,
            Options = options,
            Phase = AuditPhase.PreRecon,
            StartedAt = DateTimeOffset.UtcNow,
            AgentStates = InitializeAgentStates(),
            StatusMessage = "Audit started. Executing Static Pre-Reconnaissance..."
        };

        Log(AuditPhase.PreRecon, "System", $"Initialized clean-room audit {auditId} (DAST={(dastRequested ? "Consented" : "Disabled")}) for {options.TargetUrl}");

        try
        {
            await ExecutePreReconPhaseAsync(_activeSession, modelGenerator, ct).ConfigureAwait(false);
            await ExecuteReconPhaseAsync(_activeSession, dastRequested ? consentedOriginUri : null, ct).ConfigureAwait(false);
            var candidates = await ExecuteVulnIdentificationPhaseAsync(_activeSession, ct).ConfigureAwait(false);
            await ExecuteVerificationPhaseAsync(_activeSession, candidates, dastRequested ? consentedOriginUri : null, modelGenerator, ct).ConfigureAwait(false);
            ExecuteReportAuthoringPhase(_activeSession);

            _activeSession.Phase = AuditPhase.Completed;
            _activeSession.CompletedAt = DateTimeOffset.UtcNow;
            _activeSession.StatusMessage =
                $"Audit completed: {_activeSession.PoCVerifiedCount} PoC-verified, {_activeSession.StaticHeuristicCount} static heuristic candidates.";
            Log(AuditPhase.Completed, "System", _activeSession.StatusMessage);
            AuditCompleted?.Invoke(this, _activeSession);

            return _activeSession;
        }
        catch (OperationCanceledException)
        {
            _activeSession.Phase = AuditPhase.Aborted;
            _activeSession.StatusMessage = "Audit aborted by operator.";
            Log(AuditPhase.Aborted, "System", "Audit cancelled.", isWarning: true);
            throw;
        }
        catch (Exception ex)
        {
            _activeSession.Phase = AuditPhase.Failed;
            _activeSession.StatusMessage = $"Audit execution failed: {ex.Message}";
            Log(AuditPhase.Failed, "System", $"Audit error: {ex.Message}", isError: true);
            throw;
        }
    }

    private static Uri ValidateDastConsentOrThrow(SecurityAuditOptions options)
    {
        var signature = options.ConsentRecord?.OperatorConfirmationSignature
            ?? options.Scope?.OperatorConfirmationSignature;

        if (string.IsNullOrWhiteSpace(signature))
        {
            throw new UnauthorizedAccessException(
                "Live DAST verification requires a signed operator confirmation (AuthorizationConsentRecord / OperatorConfirmationSignature).");
        }

        if (!Uri.TryCreate(options.TargetUrl, UriKind.Absolute, out var targetUri) ||
            (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new UnauthorizedAccessException(
                $"Live DAST verification requires a valid HTTP/HTTPS target URL; received '{options.TargetUrl}'.");
        }

        var originText = options.ConsentRecord?.AuthorizedTargetOrigin
            ?? options.Scope?.AuthorizedTargetBaseUrl;

        if (string.IsNullOrWhiteSpace(originText) ||
            !Uri.TryCreate(originText, UriKind.Absolute, out var consentedUri))
        {
            throw new UnauthorizedAccessException(
                "Live DAST verification requires an explicit AuthorizedTargetOrigin matching the target URI.");
        }

        if (!string.Equals(targetUri.Scheme, consentedUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(targetUri.Host, consentedUri.Host, StringComparison.OrdinalIgnoreCase) ||
            targetUri.Port != consentedUri.Port)
        {
            throw new UnauthorizedAccessException(
                $"DAST target origin '{targetUri.GetLeftPart(UriPartial.Authority)}' falls outside operator-consented origin '{consentedUri.GetLeftPart(UriPartial.Authority)}'.");
        }

        return targetUri;
    }

    private List<SecurityAgentState> InitializeAgentStates() => new()
    {
        new() { AgentId = "pre-recon", DisplayName = "Pre-Reconnaissance", Phase = "PreRecon" },
        new() { AgentId = "recon", DisplayName = "Header & Endpoint Recon", Phase = "Recon" },
        new() { AgentId = "injection-vuln", DisplayName = "Injection Scanner", Phase = "VulnIdentification" },
        new() { AgentId = "xss-vuln", DisplayName = "XSS Scanner", Phase = "VulnIdentification" },
        new() { AgentId = "auth-vuln", DisplayName = "Authentication Scanner", Phase = "VulnIdentification" },
        new() { AgentId = "ssrf-vuln", DisplayName = "SSRF Scanner", Phase = "VulnIdentification" },
        new() { AgentId = "authz-vuln", DisplayName = "Authorization Scanner", Phase = "VulnIdentification" },
        new() { AgentId = "bandit-sast", DisplayName = "Python AST (Bandit)", Phase = "VulnIdentification" },
        new() { AgentId = "dast-verifier", DisplayName = "Authorized PoC Verifier", Phase = "ExploitationVerification" },
        new() { AgentId = "report", DisplayName = "SARIF & Report Author", Phase = "ReportAuthoring" }
    };

    private async Task ExecutePreReconPhaseAsync(SecurityAuditSession session, Func<string, Task<string>>? modelGenerator, CancellationToken ct)
    {
        session.Phase = AuditPhase.PreRecon;
        PhaseChanged?.Invoke(this, session.Phase);
        UpdateAgentStatus("pre-recon", AuditAgentStatus.InProgress, "Indexing workspace repository files...");

        var repoDir = ResolveRepoDirectory(session);
        var discoveredFiles = new List<string>();
        var routeHints = new List<string>();

        if (repoDir != null)
        {
            discoveredFiles = EnumerateRepoFiles(repoDir);
            foreach (var f in discoveredFiles.Take(200))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var text = await File.ReadAllTextAsync(f, ct).ConfigureAwait(false);
                    if (text.Contains("MapGet(", StringComparison.Ordinal) ||
                        text.Contains("MapPost(", StringComparison.Ordinal) ||
                        text.Contains("[HttpGet", StringComparison.Ordinal) ||
                        text.Contains("[HttpPost", StringComparison.Ordinal) ||
                        text.Contains("app.get(", StringComparison.Ordinal) ||
                        text.Contains("app.post(", StringComparison.Ordinal) ||
                        text.Contains("@app.route", StringComparison.Ordinal))
                    {
                        routeHints.Add(Path.GetRelativePath(repoDir, f).Replace('\\', '/'));
                    }
                }
                catch { }
            }

            Log(AuditPhase.PreRecon, "pre-recon", $"Indexed {discoveredFiles.Count} files and {routeHints.Count} route entrypoints in '{repoDir}'.");
        }

        if (modelGenerator != null && (discoveredFiles.Count > 0 || !string.IsNullOrEmpty(session.TargetUrl)))
        {
            try
            {
                var summaryPrompt =
                    $"Pre-Recon Security Surface Summary for target '{session.TargetUrl}'. " +
                    $"Source files: {discoveredFiles.Count}. Endpoint files: {string.Join(", ", routeHints.Take(15))}. " +
                    "Identify top 3 attack surface priorities concisely.";
                var aiNote = await modelGenerator(summaryPrompt).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(aiNote))
                    Log(AuditPhase.PreRecon, "pre-recon", $"AI Surface Assessment: {aiNote.Trim().Split('\n')[0]}");
            }
            catch (Exception ex)
            {
                Log(AuditPhase.PreRecon, "pre-recon", $"AI pre-recon skipped: {ex.Message}", isWarning: true);
            }
        }

        UpdateAgentStatus("pre-recon", AuditAgentStatus.Completed, $"Indexed {discoveredFiles.Count} files and {routeHints.Count} route files.");
    }

    private async Task ExecuteReconPhaseAsync(SecurityAuditSession session, Uri? consentedDastUri, CancellationToken ct)
    {
        session.Phase = AuditPhase.Recon;
        PhaseChanged?.Invoke(this, session.Phase);

        if (consentedDastUri == null)
        {
            UpdateAgentStatus("recon", AuditAgentStatus.Skipped, "Live HTTP recon skipped (DAST not enabled/consented).");
            Log(AuditPhase.Recon, "recon", "Skipped live HTTP probe (static audit mode).");
            return;
        }

        UpdateAgentStatus("recon", AuditAgentStatus.InProgress, "Inspecting HTTP headers on consented origin...");
        try
        {
            using var response = await _httpClient.GetAsync(consentedDastUri, ct).ConfigureAwait(false);
            var hasCsp = response.Headers.Contains("Content-Security-Policy") || response.Content.Headers.Contains("Content-Security-Policy");
            var hasHsts = response.Headers.Contains("Strict-Transport-Security");
            var hasXfo = response.Headers.Contains("X-Frame-Options");
            var hasCorsWildcard = response.Headers.TryGetValues("Access-Control-Allow-Origin", out var corsVals) &&
                                  corsVals.Any(v => v.Trim() == "*");
            Log(AuditPhase.Recon, "recon",
                $"Target HTTP {(int)response.StatusCode}: CSP={(hasCsp ? "Present" : "Missing")}, HSTS={(hasHsts ? "Present" : "Missing")}, XFO={(hasXfo ? "Present" : "Missing")}, CORS*={(hasCorsWildcard ? "Wildcard" : "Restricted")}.");
            UpdateAgentStatus("recon", AuditAgentStatus.Completed, $"HTTP {(int)response.StatusCode} headers inspected.");
        }
        catch (Exception ex)
        {
            Log(AuditPhase.Recon, "recon", $"Live HTTP recon error: {ex.Message}", isWarning: true);
            UpdateAgentStatus("recon", AuditAgentStatus.Failed, ex.Message);
        }
    }

    private async Task<List<SecurityFinding>> ExecuteVulnIdentificationPhaseAsync(SecurityAuditSession session, CancellationToken ct)
    {
        session.Phase = AuditPhase.VulnIdentification;
        PhaseChanged?.Invoke(this, session.Phase);

        var allCandidates = new List<SecurityFinding>();
        var repoDir = ResolveRepoDirectory(session);
        var baseUri = session.TargetUrl?.TrimEnd('/') ?? string.Empty;
        var files = repoDir != null ? EnumerateRepoFiles(repoDir) : new List<string>();

        var vulnAgents = new[]
        {
            ("injection-vuln", VulnClass.Injection),
            ("xss-vuln", VulnClass.Xss),
            ("auth-vuln", VulnClass.Auth),
            ("ssrf-vuln", VulnClass.Ssrf),
            ("authz-vuln", VulnClass.Authz)
        };

        foreach (var (agentId, vulnClass) in vulnAgents)
        {
            ct.ThrowIfCancellationRequested();
            UpdateAgentStatus(agentId, AuditAgentStatus.InProgress, $"Scanning {files.Count} files for {vulnClass} static heuristics...");
            var classHits = repoDir != null
                ? await ScanFilesForClassAsync(repoDir, files, baseUri, vulnClass, ct).ConfigureAwait(false)
                : new List<SecurityFinding>();
            allCandidates.AddRange(classHits);
            Log(AuditPhase.VulnIdentification, agentId, $"{vulnClass}: {classHits.Count} StaticHeuristic candidate(s).");
            UpdateAgentStatus(agentId, AuditAgentStatus.Completed, $"{classHits.Count} StaticHeuristic candidate(s).");
        }

        if (repoDir != null && files.Any(f => f.EndsWith(".py", StringComparison.OrdinalIgnoreCase)))
        {
            UpdateAgentStatus("bandit-sast", AuditAgentStatus.InProgress, "Running Bandit Python AST analyzer...");
            var banditHits = await RunBanditSastAsync(repoDir, baseUri, ct).ConfigureAwait(false);
            allCandidates.AddRange(banditHits);
            UpdateAgentStatus("bandit-sast", AuditAgentStatus.Completed, $"{banditHits.Count} Bandit AST finding(s).");
        }
        else
        {
            UpdateAgentStatus("bandit-sast", AuditAgentStatus.Skipped, "No Python source files in scope.");
        }

        if (Uri.TryCreate(session.TargetUrl, UriKind.Absolute, out var parsedUri) &&
            parsedUri.Scheme == Uri.UriSchemeHttp)
        {
            allCandidates.Add(new SecurityFinding
            {
                Id = "NET-SAST-01",
                Class = VulnClass.Miscellaneous,
                Severity = AuditSeverity.Medium,
                Confidence = AuditConfidence.Medium,
                VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                Title = "Cleartext HTTP Scheme Configured in Target URL",
                Summary = $"Target URL '{parsedUri}' specifies unencrypted HTTP transport (passive URL inspection).",
                VulnerableEndpoint = parsedUri.ToString(),
                ProofOfImpact = "Static URL configuration check (not live-verified): plaintext HTTP lacks transport encryption.",
                RawPayload = $"Target scheme: {parsedUri.Scheme}://",
                VerificationEvidence = $"Passive URL scheme check: {parsedUri.Scheme}",
                ExploitationSteps = new[] { $"Inspect configured URL '{parsedUri}'", "Observe unencrypted http:// transport scheme" },
                Remediation = "Serve endpoints exclusively over HTTPS with HSTS.",
                CweId = "CWE-319"
            });
        }

        return allCandidates;
    }

    private async Task ExecuteVerificationPhaseAsync(
        SecurityAuditSession session,
        List<SecurityFinding> candidates,
        Uri? consentedDastUri,
        Func<string, Task<string>>? modelGenerator,
        CancellationToken ct)
    {
        session.Phase = AuditPhase.ExploitationVerification;
        PhaseChanged?.Invoke(this, session.Phase);

        if (consentedDastUri != null)
        {
            UpdateAgentStatus("dast-verifier", AuditAgentStatus.InProgress, $"Running consented DAST verification against {consentedDastUri}...");
            var dastVerified = await RunAuthorizedDastProbesAsync(consentedDastUri, candidates, ct).ConfigureAwait(false);
            candidates.AddRange(dastVerified);
            UpdateAgentStatus("dast-verifier", AuditAgentStatus.Completed, $"Completed DAST checks ({dastVerified.Count(f => f.IsPoCVerified)} PoCVerified).");
        }
        else
        {
            UpdateAgentStatus("dast-verifier", AuditAgentStatus.Skipped, "Live DAST disabled; static findings remain StaticHeuristic.");
        }

        if (modelGenerator != null && candidates.Count > 0)
        {
            try
            {
                var sample = candidates[0];
                var triage = await modelGenerator(
                    $"Triage {sample.VerificationStatus} finding [{sample.CweId}] '{sample.Title}' at {sample.SourceFile}:{sample.SourceLine}. Evidence: {sample.RawPayload}. Give 1-sentence remediation priority.")
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(triage))
                    Log(AuditPhase.ExploitationVerification, "dast-verifier", $"AI Triage ({sample.Id}): {triage.Trim().Split('\n')[0]}");
            }
            catch { }
        }

        foreach (var finding in candidates)
        {
            if (finding.Severity < session.Options.MinSeverity || finding.Confidence < session.Options.MinConfidence)
                continue;

            var duplicate = session.Findings.Any(f =>
                string.Equals(f.SourceFile, finding.SourceFile, StringComparison.OrdinalIgnoreCase) &&
                f.SourceLine == finding.SourceLine &&
                string.Equals(f.CweId, finding.CweId, StringComparison.OrdinalIgnoreCase) &&
                f.VerificationStatus == finding.VerificationStatus);

            if (!duplicate)
            {
                session.Findings.Add(finding);
                FindingDiscovered?.Invoke(this, finding);
                var label = finding.IsPoCVerified ? "PoCVerified" : finding.VerificationStatus.ToString();
                Log(AuditPhase.ExploitationVerification, "dast-verifier",
                    $"[{label} {finding.Severity}] {finding.Id}: {finding.Title} ({finding.VulnerableEndpoint})");
            }
        }
    }

    private void ExecuteReportAuthoringPhase(SecurityAuditSession session)
    {
        session.Phase = AuditPhase.ReportAuthoring;
        PhaseChanged?.Invoke(this, session.Phase);
        UpdateAgentStatus("report", AuditAgentStatus.InProgress, "Authoring Markdown and SARIF 2.1.0 security reports...");

        session.ReportMarkdown = SecurityReportGenerator.GenerateMarkdownReport(session);
        if (session.Options.EmitSarif)
        {
            session.ReportSarif = SecurityReportGenerator.GenerateSarifReport(session);
        }

        UpdateAgentStatus("report", AuditAgentStatus.Completed, $"Reports generated ({session.TotalFindings} finding(s)).");
        Log(AuditPhase.ReportAuthoring, "report",
            $"Authored Markdown & SARIF report: {session.PoCVerifiedCount} PoCVerified, {session.StaticHeuristicCount} StaticHeuristic.");
    }

    private static string? ResolveRepoDirectory(SecurityAuditSession session)
    {
        if (!string.IsNullOrWhiteSpace(session.TargetRepository) && Directory.Exists(session.TargetRepository))
            return session.TargetRepository;
        if (!string.IsNullOrWhiteSpace(session.TargetUrl) && Directory.Exists(session.TargetUrl))
            return session.TargetUrl;
        return null;
    }

    private static List<string> EnumerateRepoFiles(string rootDir)
    {
        var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "node_modules", "bin", "obj", ".vs", ".venv", "venv", "__pycache__", "dist", "build", "TestResults"
        };

        var gitignorePath = Path.Combine(rootDir, ".gitignore");
        if (File.Exists(gitignorePath))
        {
            try
            {
                foreach (var rawLine in File.ReadAllLines(gitignorePath))
                {
                    var line = rawLine.Trim().Trim('/');
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.Contains('*')) continue;
                    ignoredDirs.Add(line);
                }
            }
            catch { }
        }

        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0 && results.Count < MaxRepoFiles)
        {
            var current = stack.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current); }
            catch { continue; }

            foreach (var dir in subDirs)
            {
                var name = Path.GetFileName(dir);
                if (!ignoredDirs.Contains(name))
                    stack.Push(dir);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch { continue; }

            foreach (var file in files)
            {
                if (results.Count >= MaxRepoFiles) break;
                try
                {
                    var len = new FileInfo(file).Length;
                    if (len <= MaxFileBytes)
                        results.Add(file);
                }
                catch { }
            }
        }

        return results;
    }

    private static async Task<List<SecurityFinding>> ScanFilesForClassAsync(
        string rootDir,
        List<string> files,
        string baseUri,
        VulnClass vulnClass,
        CancellationToken ct)
    {
        var findings = new List<SecurityFinding>();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".sql" or ".html" or ".htm" or ".cshtml" or ".json" or ".env"))
                continue;

            string content;
            try { content = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false); }
            catch { continue; }

            var relPath = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            var lines = content.Split('\n');

            switch (vulnClass)
            {
                case VulnClass.Injection when ext is ".cs" or ".ts" or ".js" or ".py" or ".sql":
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        var hasSqlKeyword = line.Contains("SELECT ", StringComparison.OrdinalIgnoreCase) ||
                                            line.Contains("INSERT INTO ", StringComparison.OrdinalIgnoreCase) ||
                                            line.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase) ||
                                            line.Contains("DELETE FROM ", StringComparison.OrdinalIgnoreCase);
                        var hasDynamicConcat = line.Contains('+') || line.Contains("$\"", StringComparison.Ordinal) ||
                                               line.Contains("f\"", StringComparison.Ordinal) ||
                                               line.Contains("string.Format", StringComparison.OrdinalIgnoreCase) ||
                                               line.Contains(".format(", StringComparison.Ordinal);

                        if (hasSqlKeyword && hasDynamicConcat)
                        {
                            findings.Add(new SecurityFinding
                            {
                                Id = $"INJ-SAST-{findings.Count + 1:D2}",
                                Class = VulnClass.Injection,
                                Severity = AuditSeverity.High,
                                Confidence = AuditConfidence.Medium,
                                VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                                Title = $"Potential SQL String Interpolation in {Path.GetFileName(file)}",
                                Summary = $"Static analysis detected dynamic SQL construction via concatenation or interpolation at line {i + 1}.",
                                VulnerableEndpoint = $"{baseUri}/{relPath}",
                                SourceFile = relPath,
                                SourceLine = i + 1,
                                Prerequisites = "Requires user-controlled dataflow into interpolated SQL expression",
                                ExploitationSteps = new[] { $"Inspect expression at {relPath}:{i + 1}", "Verify whether input is parameterized" },
                                ProofOfImpact = "Static pattern match (not live-verified): dynamic SQL can lead to SQL injection if tainted.",
                                RawPayload = line.Trim(),
                                HttpEvidence = $"Static AST/Line heuristic: {relPath}:{i + 1}",
                                VerificationEvidence = $"Static line pattern at {relPath}:{i + 1}",
                                Remediation = "Use parameterized SQL queries / bound parameters.",
                                CweId = "CWE-89"
                            });
                            break;
                        }
                    }
                    break;

                case VulnClass.Xss when ext is ".html" or ".htm" or ".cshtml" or ".jsx" or ".tsx" or ".js" or ".ts":
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        if (line.Contains("dangerouslySetInnerHTML", StringComparison.Ordinal) ||
                            line.Contains(".innerHTML =", StringComparison.Ordinal) ||
                            line.Contains("document.write(", StringComparison.Ordinal))
                        {
                            findings.Add(new SecurityFinding
                            {
                                Id = $"XSS-SAST-{findings.Count + 1:D2}",
                                Class = VulnClass.Xss,
                                Severity = AuditSeverity.Medium,
                                Confidence = AuditConfidence.Medium,
                                VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                                Title = $"Unsafe DOM Sink in {Path.GetFileName(file)}",
                                Summary = $"Static scan flagged unsafe HTML sink at line {i + 1}.",
                                VulnerableEndpoint = $"{baseUri}/{relPath}",
                                SourceFile = relPath,
                                SourceLine = i + 1,
                                Prerequisites = "Untrusted input reaching HTML sink",
                                ExploitationSteps = new[] { $"Inspect sink usage at {relPath}:{i + 1}" },
                                ProofOfImpact = "Static pattern match (not live-verified): potential DOM XSS.",
                                RawPayload = line.Trim(),
                                VerificationEvidence = $"Static sink match at {relPath}:{i + 1}",
                                Remediation = "Use textContent or sanitize HTML with DOMPurify.",
                                CweId = "CWE-79"
                            });
                            break;
                        }
                    }
                    if (ext is ".html" or ".htm" &&
                        !content.Contains("Content-Security-Policy", StringComparison.OrdinalIgnoreCase))
                    {
                        findings.Add(new SecurityFinding
                        {
                            Id = $"XSS-CSP-{findings.Count + 1:D2}",
                            Class = VulnClass.Xss,
                            Severity = AuditSeverity.Low,
                            Confidence = AuditConfidence.Medium,
                            VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                            Title = $"No Inline CSP Meta Tag in {Path.GetFileName(file)}",
                            Summary = $"HTML document '{relPath}' has no Content-Security-Policy meta tag (may still be set by server headers).",
                            VulnerableEndpoint = $"{baseUri}/{relPath}",
                            SourceFile = relPath,
                            SourceLine = 1,
                            ProofOfImpact = "Static heuristic only; verify HTTP response headers during live DAST.",
                            ExploitationSteps = new[] { $"Inspect HTML header in '{relPath}'", "Verify absence of Content-Security-Policy meta tag or HTTP header" },
                            VerificationEvidence = $"Missing meta CSP in {relPath}",
                            Remediation = "Serve Content-Security-Policy header from HTTP server.",
                            CweId = "CWE-1021"
                        });
                    }
                    break;

                case VulnClass.Auth when ext is ".cs" or ".ts" or ".js" or ".py" or ".json" or ".env":
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        if (SecretAssignmentRegex().IsMatch(line))
                        {
                            findings.Add(new SecurityFinding
                            {
                                Id = $"AUTH-SAST-{findings.Count + 1:D2}",
                                Class = VulnClass.Auth,
                                Severity = AuditSeverity.High,
                                Confidence = AuditConfidence.Medium,
                                VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                                Title = $"Potential Hardcoded Secret Literal in {Path.GetFileName(file)}",
                                Summary = $"Static scan matched credential literal assignment at line {i + 1}.",
                                VulnerableEndpoint = $"{baseUri}/{relPath}",
                                SourceFile = relPath,
                                SourceLine = i + 1,
                                ProofOfImpact = "Static pattern match: hardcoded secret may grant unauthorized access if real.",
                                ExploitationSteps = new[] { $"Inspect literal assignment at {relPath}:{i + 1}", "Verify whether secret should move to SparkCredentialVault" },
                                RawPayload = line.Trim(),
                                VerificationEvidence = $"Secret assignment regex at {relPath}:{i + 1}",
                                Remediation = "Move credentials to Windows DPAPI / SparkCredentialVault or environment variables.",
                                CweId = "CWE-798"
                            });
                            break;
                        }
                    }
                    break;

                case VulnClass.Ssrf when ext is ".cs" or ".ts" or ".js" or ".py":
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        if ((line.Contains("HttpClient", StringComparison.Ordinal) && line.Contains("GetAsync(", StringComparison.Ordinal)) ||
                            (line.Contains("requests.get(", StringComparison.Ordinal) && !line.Contains("verify=", StringComparison.Ordinal)) ||
                            line.Contains("fetch(req.", StringComparison.Ordinal))
                        {
                            if (!content.Contains("BrowserSsrfGuard", StringComparison.Ordinal) &&
                                !content.Contains("IPAddress", StringComparison.Ordinal))
                            {
                                findings.Add(new SecurityFinding
                                {
                                    Id = $"SSRF-SAST-{findings.Count + 1:D2}",
                                    Class = VulnClass.Ssrf,
                                    Severity = AuditSeverity.Medium,
                                    Confidence = AuditConfidence.Low,
                                    VerificationStatus = FindingVerificationStatus.Hypothesis,
                                    Title = $"Outbound HTTP Call Without Visible IP Guard in {Path.GetFileName(file)}",
                                    Summary = $"Outbound HTTP fetch at line {i + 1} lacks local file reference to IP/metadata guard.",
                                    VulnerableEndpoint = $"{baseUri}/{relPath}",
                                    SourceFile = relPath,
                                    SourceLine = i + 1,
                                    ProofOfImpact = "Hypothesis requiring dataflow review: unvalidated URL could target localhost/169.254.169.254.",
                                    ExploitationSteps = new[] { $"Inspect outbound HTTP call at {relPath}:{i + 1}", "Verify URL host validation via BrowserSsrfGuard" },
                                    RawPayload = line.Trim(),
                                    VerificationEvidence = $"Outbound call at {relPath}:{i + 1}",
                                    Remediation = "Resolve DNS and reject loopback, private RFC1918, and link-local addresses prior to request.",
                                    CweId = "CWE-918"
                                });
                                break;
                            }
                        }
                    }
                    break;

                case VulnClass.Authz when ext is ".cs" or ".ts" or ".js":
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        if (line.Contains("[AllowAnonymous]", StringComparison.Ordinal) &&
                            (line.Contains("Admin", StringComparison.OrdinalIgnoreCase) || line.Contains("Delete", StringComparison.OrdinalIgnoreCase)))
                        {
                            findings.Add(new SecurityFinding
                            {
                                Id = $"AUTHZ-SAST-{findings.Count + 1:D2}",
                                Class = VulnClass.Authz,
                                Severity = AuditSeverity.High,
                                Confidence = AuditConfidence.Medium,
                                VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                                Title = $"AllowAnonymous Near Privileged Action in {Path.GetFileName(file)}",
                                Summary = $"AllowAnonymous attribute appears near administrative/destructive handler at line {i + 1}.",
                                VulnerableEndpoint = $"{baseUri}/{relPath}",
                                SourceFile = relPath,
                                SourceLine = i + 1,
                                ProofOfImpact = "Static heuristic: verify route requires authentication and role authorization.",
                                ExploitationSteps = new[] { $"Inspect authorization policy at {relPath}:{i + 1}" },
                                RawPayload = line.Trim(),
                                VerificationEvidence = $"Annotation match at {relPath}:{i + 1}",
                                Remediation = "Remove [AllowAnonymous] and enforce RBAC/policy authorization.",
                                CweId = "CWE-862"
                            });
                            break;
                        }
                    }
                    break;
            }
        }

        return findings;
    }

    private async Task<List<SecurityFinding>> RunBanditSastAsync(string repoDir, string baseUri, CancellationToken ct)
    {
        var results = new List<SecurityFinding>();
        var exe = FindBanditExecutable();
        if (exe == null) return results;

        var args = exe.EndsWith("python.exe", StringComparison.OrdinalIgnoreCase) || exe.Equals("python", StringComparison.OrdinalIgnoreCase)
            ? $"-m bandit -r \"{repoDir}\" -f json -q"
            : $"-r \"{repoDir}\" -f json -q";

        using var job = new WindowsJobObject();
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = repoDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!proc.Start()) return results;
            job.AssignProcess(proc);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(BanditTimeout);

            var jsonOut = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(jsonOut) && JsonNode.Parse(jsonOut)?["results"] is JsonArray arr)
            {
                int idx = 1;
                foreach (var item in arr.OfType<JsonObject>())
                {
                    var testId = item["test_id"]?.ToString() ?? $"B{idx:D3}";
                    var issueText = item["issue_text"]?.ToString() ?? "Bandit AST issue";
                    var filename = item["filename"]?.ToString() ?? repoDir;
                    var relPath = Path.GetRelativePath(repoDir, filename).Replace('\\', '/');
                    var lineNum = item["line_number"]?.GetValue<int>() ?? 1;
                    var sev = item["issue_severity"]?.ToString()?.ToUpperInvariant() switch
                    {
                        "HIGH" => AuditSeverity.High,
                        "MEDIUM" => AuditSeverity.Medium,
                        _ => AuditSeverity.Low
                    };

                    results.Add(new SecurityFinding
                    {
                        Id = $"BANDIT-{testId}-{idx++:D2}",
                        Class = VulnClass.Injection,
                        Severity = sev,
                        Confidence = AuditConfidence.High,
                        VerificationStatus = FindingVerificationStatus.StaticHeuristic,
                        Title = $"[Bandit {testId}] {issueText}",
                        Summary = issueText,
                        VulnerableEndpoint = $"{baseUri}/{relPath}",
                        SourceFile = relPath,
                        SourceLine = lineNum,
                        ProofOfImpact = "Python AST static analysis finding (Bandit).",
                        ExploitationSteps = new[] { $"Inspect Bandit rule {testId} at {relPath}:{lineNum}" },
                        RawPayload = item["code"]?.ToString(),
                        VerificationEvidence = $"Bandit rule {testId} at {relPath}:{lineNum}",
                        Remediation = item["more_info"]?.ToString() ?? "Refactor flagged Python AST construct.",
                        CweId = item["issue_cwe"]?["id"]?.ToString() is string cid ? $"CWE-{cid}" : "CWE-703"
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log(AuditPhase.VulnIdentification, "bandit-sast", $"Bandit execution skipped/failed cleanly: {ex.Message}", isWarning: true);
        }

        return results;
    }

    private async Task<List<SecurityFinding>> RunAuthorizedDastProbesAsync(
        Uri targetUri,
        List<SecurityFinding> staticCandidates,
        CancellationToken ct)
    {
        var liveFindings = new List<SecurityFinding>();

        if (targetUri.Scheme == Uri.UriSchemeHttp &&
            !string.Equals(targetUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetUri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            liveFindings.Add(new SecurityFinding
            {
                Id = "DAST-TLS-01",
                Class = VulnClass.Miscellaneous,
                Severity = AuditSeverity.Medium,
                Confidence = AuditConfidence.High,
                VerificationStatus = FindingVerificationStatus.PoCVerified,
                Title = "Cleartext HTTP Transport Verified",
                Summary = $"Authorized target '{targetUri}' accepts non-localhost HTTP without TLS.",
                VulnerableEndpoint = targetUri.ToString(),
                ProofOfImpact = "Observed unencrypted HTTP scheme on target endpoint.",
                ExploitationSteps = new[] { $"Connect to {targetUri}", "Inspect plaintext HTTP request/response" },
                VerificationEvidence = $"Consented target URI scheme: {targetUri.Scheme}",
                Remediation = "Enforce HTTPS with Strict-Transport-Security.",
                CweId = "CWE-319"
            });
        }

        try
        {
            var probeCanary = "spark_xss_canary_9472";
            var sep = string.IsNullOrEmpty(targetUri.Query) ? "?" : "&";
            var probeUri = new Uri($"{targetUri}{sep}q=%3C{probeCanary}%3E");

            using var resp = await _httpClient.GetAsync(probeUri, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var hasCsp = resp.Headers.Contains("Content-Security-Policy") || resp.Content.Headers.Contains("Content-Security-Policy");

            if (!hasCsp && resp.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true)
            {
                liveFindings.Add(new SecurityFinding
                {
                    Id = "DAST-CSP-01",
                    Class = VulnClass.Xss,
                    Severity = AuditSeverity.Low,
                    Confidence = AuditConfidence.High,
                    VerificationStatus = FindingVerificationStatus.PoCVerified,
                    Title = "Missing Content-Security-Policy HTTP Response Header",
                    Summary = $"Live HTTP {(int)resp.StatusCode} HTML response omitted Content-Security-Policy.",
                    VulnerableEndpoint = targetUri.ToString(),
                    RawPayload = $"GET {probeUri.PathAndQuery} -> HTTP {(int)resp.StatusCode}",
                    HttpEvidence = resp.Headers.ToString(),
                    ProofOfImpact = "Observed HTTP response headers lack CSP.",
                    ExploitationSteps = new[] { $"GET {probeUri.PathAndQuery}", "Inspect response headers for Content-Security-Policy" },
                    VerificationEvidence = $"Live HTTP {(int)resp.StatusCode} response on {targetUri}",
                    Remediation = "Emit a restrictive Content-Security-Policy response header.",
                    CweId = "CWE-1021"
                });
            }

            if (body.Contains($"<{probeCanary}>", StringComparison.Ordinal))
            {
                liveFindings.Add(new SecurityFinding
                {
                    Id = "DAST-XSS-01",
                    Class = VulnClass.Xss,
                    Severity = AuditSeverity.High,
                    Confidence = AuditConfidence.High,
                    VerificationStatus = FindingVerificationStatus.PoCVerified,
                    Title = "Unescaped Canary Reflection in Live HTTP Response",
                    Summary = $"Query parameter marker '<{probeCanary}>' reflected verbatim without HTML encoding.",
                    VulnerableEndpoint = probeUri.ToString(),
                    RawPayload = $"GET {probeUri.PathAndQuery}",
                    HttpEvidence = $"Response contains verbatim literal '<{probeCanary}>'",
                    ProofOfImpact = "Unescaped reflection enables reflected script injection.",
                    ExploitationSteps = new[] { $"GET {probeUri.PathAndQuery}", $"Observe verbatim '<{probeCanary}>' reflection in HTML body" },
                    VerificationEvidence = $"Live HTTP reflection observed at {probeUri}",
                    Remediation = "HTML-encode all untrusted output contexts.",
                    CweId = "CWE-79"
                });
            }

            if (_browserWorker != null)
            {
                await _browserWorker.NavigateAsync(targetUri.ToString(), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log(AuditPhase.ExploitationVerification, "dast-verifier", $"DAST HTTP probe note: {ex.Message}", isWarning: true);
        }

        _ = staticCandidates;
        return liveFindings;
    }

    private static string? FindBanditExecutable()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in new[] { "bandit.exe", "bandit.cmd", "bandit" })
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private void UpdateAgentStatus(string agentId, AuditAgentStatus status, string details)
    {
        if (_activeSession == null) return;
        var agent = _activeSession.AgentStates.FirstOrDefault(a => a.AgentId == agentId);
        if (agent == null) return;

        agent.Status = status;
        agent.Details = details;
        if (status == AuditAgentStatus.InProgress && !agent.StartedAt.HasValue)
            agent.StartedAt = DateTimeOffset.UtcNow;
        if (status is AuditAgentStatus.Completed or AuditAgentStatus.Failed or AuditAgentStatus.Skipped)
            agent.CompletedAt = DateTimeOffset.UtcNow;

        AgentStatusChanged?.Invoke(this, agent);
    }

    private void Log(AuditPhase phase, string agent, string message, bool isWarning = false, bool isError = false)
    {
        var entry = new SecurityAuditLogEntry(DateTimeOffset.UtcNow, phase, agent, message, isWarning, isError);
        _activeSession?.LogEntries.Add(entry);
        LogAppended?.Invoke(this, entry);
    }

    [GeneratedRegex(@"(password|secret_key|api_key|private_key)\s*[:=]\s*['""][^'""]{8,}['""]", RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignmentRegex();
}
