using System.Runtime.InteropServices;
using System.Text.Json;
using Lonnii.Shared.Contracts;

namespace Lonnii.Api.Features.Infrastructure;

/// <summary>
/// Keeps the shop's server awake. Until now nothing told Windows that this computer serves the tills,
/// so after its sleep delay (often 15-30 minutes without mouse or keyboard) it went to sleep: the tills
/// lost their server and the dashboard showed the shop "Serveur silencieux" (found 2026-12-04).
///
/// <para>
/// A Windows power request, the official way and the one <c>powercfg /requests</c> lists with our reason:
/// <b>system required</b> - the computer stays awake but the screen still turns off on its own delay. A
/// computer with "Modern Standby" (recent laptops, <c>powercfg /a</c> shows "S0 Low Power Idle") may still
/// drop into standby when the screen turns off, whatever we ask; for those, an administrator can choose
/// "Garder l'écran allumé" in Configuration, which adds a <b>display required</b> request on this computer
/// only. What we never override: a closed lid, and Windows' own critical-battery action.
/// </para>
///
/// <para>Only a shop's computer (SQLite, Windows) asks anything; our server and tests just report
/// <see cref="HostPowerDto.Supported"/> false.</para>
/// </summary>
public sealed class HostPower : IHostedService
{
    private const string Reason = "Lonnii : serveur de la boutique (les caisses et les téléphones s'y connectent)";

    private readonly string _settingsPath;
    private readonly bool _enabled;
    private readonly ILogger<HostPower> _logger;
    private readonly object _gate = new();

    private IntPtr _request = IntPtr.Zero;
    private IntPtr _reason = IntPtr.Zero;
    private bool _systemHeld;
    private bool _displayHeld;
    private bool _keepScreenOn;

    public HostPower(string dataDirectory, bool enabled, ILogger<HostPower> logger)
    {
        _settingsPath = Path.Combine(dataDirectory, "power.json");
        _enabled = enabled && OperatingSystem.IsWindows();
        _logger = logger;
        _keepScreenOn = ReadSettings().KeepScreenOn;
    }

    /// <summary>Whether this computer has Modern Standby (read once: it does not change while running).</summary>
    public bool ModernStandby { get; } = OperatingSystem.IsWindows() && Capabilities().AoAc;

    private bool LidPresent { get; } = OperatingSystem.IsWindows() && Capabilities().Lid;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_enabled) return Task.CompletedTask;
        lock (_gate) Apply();
        if (ModernStandby)
            _logger.LogInformation("Ordinateur à veille moderne : le serveur peut s'arrêter quand l'écran s'éteint{Note}",
                _keepScreenOn ? " (écran gardé allumé)" : " - option « Garder l'écran allumé » dans Configuration");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_request != IntPtr.Zero)
            {
                if (_systemHeld) PowerClearRequest(_request, PowerRequestType.SystemRequired);
                if (_displayHeld) PowerClearRequest(_request, PowerRequestType.DisplayRequired);
                CloseHandle(_request);
                _request = IntPtr.Zero;
                _systemHeld = _displayHeld = false;
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Where this computer stands, for Configuration and the dashboard.</summary>
    public HostPowerDto Status()
    {
        bool? onBattery = null;
        if (OperatingSystem.IsWindows() && GetSystemPowerStatus(out var status))
        {
            var noBattery = (status.BatteryFlag & 128) != 0;
            onBattery = noBattery ? false : status.ACLineStatus switch { 0 => true, 1 => false, _ => null };
        }

        lock (_gate)
            return new HostPowerDto(_enabled, _systemHeld, ModernStandby, _keepScreenOn, _displayHeld, onBattery, LidPresent);
    }

    /// <summary>Turns "Garder l'écran allumé" on or off for this computer, at once and for good (power.json).</summary>
    public HostPowerDto SetKeepScreenOn(bool keepScreenOn)
    {
        lock (_gate)
        {
            _keepScreenOn = keepScreenOn;
            WriteSettings(new PowerSettings(keepScreenOn));
            if (_enabled) Apply();
        }
        return Status();
    }

    /// <summary>Holds "system required" always, and "display required" when chosen. Called under the lock.</summary>
    private void Apply()
    {
        if (_request == IntPtr.Zero)
        {
            _reason = Marshal.StringToHGlobalUni(Reason); // kept for the life of the process, as the request is
            var context = new ReasonContext { Version = 0, Flags = 1 /* POWER_REQUEST_CONTEXT_SIMPLE_STRING */, SimpleReasonString = _reason };
            var handle = PowerCreateRequest(ref context);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                _logger.LogWarning("Impossible de demander à Windows de garder le serveur éveillé (erreur {Code})", Marshal.GetLastWin32Error());
                return;
            }
            _request = handle;
        }

        if (!_systemHeld)
        {
            _systemHeld = PowerSetRequest(_request, PowerRequestType.SystemRequired);
            if (!_systemHeld) _logger.LogWarning("Windows a refusé de garder le serveur éveillé (erreur {Code})", Marshal.GetLastWin32Error());
        }

        if (_keepScreenOn && !_displayHeld)
            _displayHeld = PowerSetRequest(_request, PowerRequestType.DisplayRequired);
        else if (!_keepScreenOn && _displayHeld && PowerClearRequest(_request, PowerRequestType.DisplayRequired))
            _displayHeld = false;
    }

    private sealed record PowerSettings(bool KeepScreenOn);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private PowerSettings ReadSettings()
    {
        try
        {
            return File.Exists(_settingsPath)
                ? JsonSerializer.Deserialize<PowerSettings>(File.ReadAllText(_settingsPath), Json) ?? new(false)
                : new(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(false);
        }
    }

    private void WriteSettings(PowerSettings settings)
    {
        var temp = _settingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        File.Move(temp, _settingsPath, overwrite: true);
    }

    // --- Windows ---------------------------------------------------------------------------------

    private enum PowerRequestType { DisplayRequired = 0, SystemRequired = 1 }

    /// <summary>REASON_CONTEXT with a simple string; the two spare pointers cover the union's detailed form.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr SimpleReasonString;
        private IntPtr _spare1;
        private IntPtr _spare2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr request, PowerRequestType type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr request, PowerRequestType type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>SYSTEM_POWER_CAPABILITIES is 76 bytes of mostly one-byte flags: LidPresent at 2, AoAc
    /// (Modern Standby) at 20. Read as bytes rather than marshalled as a struct.</summary>
    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities([Out] byte[] capabilities);

    private static (bool AoAc, bool Lid) Capabilities()
    {
        try
        {
            var caps = new byte[128];
            return GetPwrCapabilities(caps) ? (caps[20] != 0, caps[2] != 0) : (false, false);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return (false, false);
        }
    }
}
