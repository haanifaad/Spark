using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Divisions;

namespace OpenClawTray.Presentation;

/// <summary>
/// Service contract for the SPARK Workspace Mode host, managing division-level view
/// activations across Chat, Work, Code, Study, Creative, and VoiceMode.
/// </summary>
public interface IModeWorkspaceHost
{
    Task ActivateModeAsync(SparkDivision division, object? navigationParam, CancellationToken ct = default);
    SparkDivision CurrentDivision { get; }
}
