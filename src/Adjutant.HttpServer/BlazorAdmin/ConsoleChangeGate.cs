using System.Diagnostics;
using Adjutant.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// One change at a time for every change that can take away the last way into the console:
/// a user's role, enabled state or allow-list entry (Users page), a sign-in provider and admin
/// token login (Settings page). Each such change checks the last-admin guard and then writes;
/// without one shared gate, two changes on different pages could each pass the check and
/// together lock everyone out.
///
/// The guard reads <see cref="AdminAuthConfiguration"/> through <see cref="IOptionsMonitor{T}"/>,
/// which reloads a moment after the settings file is written. A change that writes the file
/// therefore waits, inside the gate, until the reload shows it (<see cref="WaitForReloadAsync"/>),
/// so the next change checks against the settings as they are now, not as they were.
/// </summary>
public sealed class ConsoleChangeGate(IOptionsMonitor<AdminAuthConfiguration> adminAuth, ILogger<ConsoleChangeGate> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>How long <see cref="WaitForReloadAsync"/> waits for the reload. Settable for tests.</summary>
    internal TimeSpan ReloadTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Runs <paramref name="change"/> while no other guarded change runs.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> change, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await change();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Waits until the reloaded settings satisfy <paramref name="applied"/>, for at most
    /// <see cref="ReloadTimeout"/>. A setting that never shows up (for example one that an
    /// environment variable overrides) ends the wait at the timeout: the guard then checks
    /// against the settings that are in effect, which is right.
    /// </summary>
    public async Task WaitForReloadAsync(Func<AdminAuthConfiguration, bool> applied, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        while (!applied(adminAuth.CurrentValue))
        {
            if (clock.Elapsed >= ReloadTimeout)
            {
                logger.LogWarning(
                    "The console settings did not reload within {Timeout}; the next change is checked against the settings in effect.",
                    ReloadTimeout);
                return;
            }

            await Task.Delay(50, cancellationToken);
        }
    }
}
