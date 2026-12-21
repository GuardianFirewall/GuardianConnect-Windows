using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using GuardianConnect.Abstractions;
using GuardianConnect.API;
using GuardianConnect.Shared;
using GuardianConnect.VPNTransports;
using GuardianFirewallService;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace GuardianConnect.Services;

public static class ServicePowerEventsHandler
{
    private const string ast20 = "********************";
    private const string at20 = "@@@@@@@@@@@@@@@@@@@@";
    private const string dash20 = "--------------------";
    private const string eql20 = "====================";
    private const string pct20 = "%%%%%%%%%%%%%%%%%%%%";
    private const string hash20 = "####################";
    private const string plus20 = "++++++++++++++++++++";

    private static int _powerTransitionState = (int)Common.PowerTransitionStates.Running;

    private static Common.PowerTransitionStates CurrentPowerTransitionState
    {
        get => (Common.PowerTransitionStates)Volatile.Read(ref _powerTransitionState);
        set
        {
            Volatile.Write(ref _powerTransitionState, (int)value);
            if (value == Common.PowerTransitionStates.Suspend) PersistSessionFlag(PowerSessionFlags.Suspended, true);
            else if (value == Common.PowerTransitionStates.Resume) PersistSessionFlag(PowerSessionFlags.Suspended, false);
        }
    }

    // The suspend state lives in memory, and the service process can be ended and
    // restarted while the machine sleeps (for example under Modern Standby), which
    // would lose it: the new process would neither treat the wake as a resume nor
    // reconnect. The state is mirrored to a DWORD in a volatile HKLM key, which
    // survives a service restart but is discarded at reboot, so a stale flag cannot
    // reconnect after a later boot.
    private const string kGRDPowerSessionStateKeyPath = @"Software\GuardianFirewall\kGRDPowerSessionState";
    private const string kGRDPowerSessionFlags = "kGRDPowerSessionFlags";

    [Flags]
    private enum PowerSessionFlags
    {
        None = 0,
        Suspended = 1 << 0,
        ConnectedAtSuspend = 1 << 1,
    }

    private static readonly Lock SessionFlagsLock = new();

    private static void PersistSessionFlag(PowerSessionFlags flag, bool set)
    {
        lock (SessionFlagsLock)
        {
            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(kGRDPowerSessionStateKeyPath,
                    RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
                var flags = ReadSessionFlags(key);
                flags = set ? flags | flag : flags & ~flag;
                key.SetValue(kGRDPowerSessionFlags, (int)flags, RegistryValueKind.DWord);
            }
            catch (Exception e)
            {
                Logger.LogWarning($"PersistSessionFlag: could not {(set ? "set" : "clear")} {flag}: {e.Message}");
            }
        }
    }

    private static PowerSessionFlags ReadSessionFlags(RegistryKey? key) =>
        key?.GetValue(kGRDPowerSessionFlags) is int value ? (PowerSessionFlags)value : PowerSessionFlags.None;

    private static PowerSessionFlags PersistedSessionFlags()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(kGRDPowerSessionStateKeyPath);
            return ReadSessionFlags(key);
        }
        catch (Exception e)
        {
            Logger.LogWarning($"PersistedSessionFlags: could not read: {e.Message}");
            return PowerSessionFlags.None;
        }
    }

    /// <summary>
    /// Restores the suspend state a previous service process persisted in this
    /// boot session, so a wake after a restart is still handled as a resume.
    /// </summary>
    private static void RestoreSessionStateAfterRestart()
    {
        var flags = PersistedSessionFlags();
        var connected = flags.HasFlag(PowerSessionFlags.ConnectedAtSuspend);
        var suspended = flags.HasFlag(PowerSessionFlags.Suspended);
        if (connected)
            VPNStatusAtSuspendTime = ITransportProvider.VPNProviderStatus.VPNStatusConnected;
        if (suspended)
            Volatile.Write(ref _powerTransitionState, (int)Common.PowerTransitionStates.Suspend);
        if (connected || suspended)
            Logger.LogInformation(
                $"RestoreSessionStateAfterRestart: restored from the previous service process: connected at suspend={connected}, suspended={suspended}");
    }

    /// <summary>
    /// True while the system is in a Suspend or Resume transition. KillSwitchService
    /// reads this to decide whether a VPN drop should be treated as planned (transitions)
    /// vs unplanned (genuine network blip during normal operation). Suspend-induced drops
    /// must be treated as planned so PerformResumeActions can resolve DNS and re-dial
    /// without the kill-switch DNS-block blocking the resume reconnect.
    /// </summary>
    public static bool IsInPowerTransition
    {
        get
        {
            var s = CurrentPowerTransitionState;
            return s == Common.PowerTransitionStates.Suspend
                || s == Common.PowerTransitionStates.Resume;
        }
    }

    private static ITransportProvider.VPNProviderStatus VPNStatusAtSuspendTime =
        ITransportProvider.VPNProviderStatus.VPNStatusInvalid;

    private static CancellationTokenSource? _resumeCts;

    private static ILogger _logger = NullLogger.Instance;

    public static ILogger Logger
    {
        get
        {
            if (_logger == NullLogger.Instance) _logger = StaticLoggerFactory.CreateLogger("ServicePowerEventsHandler");
            return _logger;
        }
    }


    internal static bool ConnectedAtSuspendTime()
    {
        return VPNStatusAtSuspendTime == ITransportProvider.VPNProviderStatus.VPNStatusConnected;
    }

    internal static void SetConnectedAtSuspendTime()
    {
        VPNStatusAtSuspendTime = ITransportProvider.VPNProviderStatus.VPNStatusConnected;
        PersistSessionFlag(PowerSessionFlags.ConnectedAtSuspend, true);
        Logger.LogInformation(
            $"SetVPNStateAtSuspendTime() called from Poller... VPNStatusAtSuspendTime now set to {VPNStatusAtSuspendTime}");
    }

    internal static void ResetVpnStatusAtSuspendTime()
    {
        VPNStatusAtSuspendTime = ITransportProvider.VPNProviderStatus.VPNStatusInvalid;
        PersistSessionFlag(PowerSessionFlags.ConnectedAtSuspend, false);
    }

    public static void SetupServicePowerEventsHandler()
    {
        Logger.LogInformation("ServicePowerEventsHandler.SetupServicePowerEventsHandler: TESTING LOG!");
        //SystemEvents.PowerModeChanged += SystemEventsOnPowerModeChanged;
        //NetworkChange.NetworkAddressChanged += NetworkChangeOnNetworkAddressChanged;
        //NetworkChange.NetworkAvailabilityChanged += NetworkChangeOnNetworkAvailabilityChanged;
        //PowerTransitionMonitor.RegisterForPowerNotifications(PowerChangeNotifyCallbackRoutine);
        // Add Resume function to VPNTransportIKEV2 delegate for sake of Disconnect recovery
        VPNTransportIKEV2.PowerResumeActions = PerformResumeActions;
        VPNTransportIKEV2.SetVPNStateAtSuspend = SetConnectedAtSuspendTime;
        VPNTransportIKEV2.ResetVPNStateAtSuspend = ResetVpnStatusAtSuspendTime;
        RestoreSessionStateAfterRestart();
    }

    public static void NetworkChangeOnNetworkAddressChanged(object? sender, EventArgs e)
    {
        Logger.LogInformation(
            $"{at20} ServicePowerEventsHandler. NetworkChangeOnNetworkAddressChanged: Network address changed. GetIsNetworkAvailable = {NetworkInterface.GetIsNetworkAvailable()}");
        var adapters = NetworkInterface.GetAllNetworkInterfaces();
        var logLines = new List<string>();
        var byType = new SortedDictionary<string, List<string>>();
        foreach (var n in adapters)
        {
            // Let's skip some we don't care about
            if (n.Description.Contains("Microsoft Wi-Fi Direct Virtual Adapter")) continue;
            if (n.Description.Contains("Microsoft Kernel Debug Network Adapter")) continue;
            if (n.Description.Contains("Bluetooth")) continue;
            if (n.Description.Contains("Teredo")) continue;
            if (n.Description.Contains("6to4")) continue;
            if (n.Description.Contains("IP-HTTPS")) continue;
            if (n.Description.Contains("Software Loopback Interface")) continue;
            if (n.Description.Contains("Network Monitor")) continue;
            var nit = n.NetworkInterfaceType.ToString();
            if (!byType.Keys.Contains(nit)) byType.Add(nit, new List<string>());
            var line = $"{n.OperationalStatus} - '{n.Name}' [Desc: '{n.Description}']";
            byType[nit].Add($"\t{line}");
        }

        logLines.Add(Environment.NewLine);
        foreach (var item in byType)
        {
            logLines.Add($"{item.Key}:");
            item.Value.Sort();
            logLines.AddRange(item.Value);
        }

        Logger.LogInformation(string.Join(Environment.NewLine, logLines));
    }

    public static void NetworkChangeOnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        // Check network availability.
        // If unavailable and we've already set Suspend mode (handled), then ignore, else set Suspend and do PerformSuspend...
        // If available and we were already in Resume or Running, then ignore, else set Resume and do PerformResume...

        Logger.LogInformation($"{at20} Network availability changed to {e.IsAvailable} {at20}");
        if (e.IsAvailable)
        {
            if (CurrentPowerTransitionState == Common.PowerTransitionStates.Running
                || CurrentPowerTransitionState == Common.PowerTransitionStates.Resume)
            {
                Logger.LogInformation(
                    $"{at20} CurentPowerTransitionState is already {CurrentPowerTransitionState} so ignoring NC... {at20}");
                return;
            }

            CurrentPowerTransitionState = Common.PowerTransitionStates.Resume;
            Logger.LogInformation(
                $"{at20} CurrentPowerTransitionState set to 'Resume' - calling PerformResumeActions... {at20}");
            PerformResumeActions();
        }
        else
        {
            if (CurrentPowerTransitionState == Common.PowerTransitionStates.Suspend)
            {
                Logger.LogInformation(
                    $"{at20} Ignoring Network UNAVAILABLE event since we already have CurrentPowerTransitionState set to 'Suspend' {at20}");
                return;
            }

            CurrentPowerTransitionState = Common.PowerTransitionStates.Suspend;
            Logger.LogInformation(
                $"{at20} CurrentPowerTransitionState set to 'Suspend' - calling PerformSuspendActions... {at20}");
            PerformSuspendActions();
        }
    }

    private static uint PowerChangeNotifyCallbackRoutine(IntPtr Context, uint powerNotificationType, IntPtr Setting)
    {
        var settingValue = Setting.ToInt32();
        var contextValue = Context.ToInt32();
        var incomingPowerNotificationType =
            (Common.PowerNotificationTypes)Enum.ToObject(typeof(Common.PowerNotificationTypes), powerNotificationType);
        Logger.LogInformation(
            $"************** PowerChangeNotifyCallbackRoutine - powerNotificationType = {incomingPowerNotificationType}, Context={contextValue}, Setting={settingValue}");

        // Do something per notification
        switch (incomingPowerNotificationType)
        {
            case Common.PowerNotificationTypes.PBT_APMSUSPEND:
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Running)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Suspend;
                    PerformSuspendActions();
                }

                break;
            case Common.PowerNotificationTypes.PBT_APMRESUMEAUTOMATIC:
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Suspend)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Resume;
                    PerformResumeActions();
                }

                break;
        }

        return 0;
    }


    private static void SystemEventsOnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                Logger.LogInformation(
                    "*************** SystemEventsOnPowerModeChanged: SYSTEM IS SUSPENDING! - WE WILL SUSPEND ANY BACKGROUND TASKS.");
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Running)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Suspend;
                    PerformSuspendActions();
                }

                break;
            case PowerModes.Resume:
                Logger.LogInformation(
                    "*************** SystemEventsOnPowerModeChanged: SYSTEM IS RESUMING! - WE WILL RESUME ANY BACKGROUND TASKS.");
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Suspend)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Resume;
                    PerformResumeActions();
                }

                break;
// This is a Battery/AC state change - not going to log this for now - too noisy on laptops
//#if TRACKINGTHIS
            case PowerModes.StatusChange:
                Logger.LogInformation(
                    "*************** SystemEventsOnPowerModeChanged: SYSTEM HAS POWER STATUS CHANGE!!");
                break;
//#endif
        }
    }

    private static void PerformSuspendActions()
    {
        Logger.LogInformation("*************** PerformSuspendActions ...");

        // Cancel any in-progress resume retry loop from a prior cycle.
        // Do NOT dispose here -- the resume thread may still hold the token.
        // PerformResumeActions is responsible for disposing its own CTS.
        if (_resumeCts != null)
        {
            Logger.LogInformation("*************** PerformSuspendActions: Cancelling in-progress PerformResumeActions...");
            _resumeCts.Cancel();
        }

        if (VPNStatusAtSuspendTime == ITransportProvider.VPNProviderStatus.VPNStatusConnected)
        {
            // If VPN connected - it will disconnect when network stack collapses - we'll get it on the way up
            var vpnStatusRightNow = VPNTransportIKEV2.GetCurrentVPNState();
            if (vpnStatusRightNow == ITransportProvider.VPNProviderStatus.VPNStatusConnected)
            {
                // We need to do a clean disconnect now - filters too ugly - messes up reconnect
                Logger.LogInformation(
                    "************** PowerChangeNotifyCallbackRoutine - Calling VPNTransportIKEV1.PowerSuspendVPNConnection...");
                VPNTransportIKEV2.PowerSuspendVPNConnection(VPNStatusAtSuspendTime ==
                                                            ITransportProvider.VPNProviderStatus.VPNStatusDisconnected);

                // The suspend path stopped the tunnel outside DisconnectVPNConnection,
                // so the dispatcher's _activeTransport would otherwise go stale and
                // block the next connect after resume. Tell it the transport is gone.
                GuardianNPCommandDispatcher.NotifyTransportTornDownExternally();
            }
        }
    }

    internal static void PerformResumeActions()
    {
        Logger.LogInformation("*************** PerformResumeActions ...");

        // Dispose any previous CTS (safe here since we own it), then create a new one
        var previousCts = Interlocked.Exchange(ref _resumeCts, new CancellationTokenSource());
        previousCts?.Cancel();
        previousCts?.Dispose();
        var ct = _resumeCts.Token;

        // We don't care if user brought us out or not - we are resuming
        // IF we were connected, then reconnect now
        Logger.LogInformation(
            $"*************** PerformResumeActions: VPNStatusAtSuspendTime was '{VPNStatusAtSuspendTime}'");
        if (VPNStatusAtSuspendTime == ITransportProvider.VPNProviderStatus.VPNStatusConnected)
        {
            ErrorResponse errorResponse;
            var defaultRetries = Common.DefaultPowerResumeReconnectAttempts;
            var SavedResumeParemeters =
                RegistrySettings.RetrieveGuardianUserSettings(Common.kVpnCallParametersForReboot);
            var vpnResumeParameters = JsonSerializer.Deserialize<VPNCallParameters>(SavedResumeParemeters,
                VPNCallParametersJsonContext.Default.VPNCallParameters);

            var host = vpnResumeParameters?.VpnHostName ?? string.Empty;
            Logger.LogInformation("************** PerformResumeActions - VPN WAS CONNECTED AT SUSPENSION.");

            // Validate host before entering retry loops
            if (string.IsNullOrWhiteSpace(host))
            {
                Logger.LogInformation("************** PerformResumeActions: VPN host is empty -- cannot resume. Aborting.");
                ResetStateIfStillResuming();
                return;
            }

            // A service restarted during sleep starts with empty in-memory parameters;
            // PowerResumeVPNConnection dials from them, so take the saved copy instead.
            if (string.IsNullOrEmpty(VPNTransportIKEV2.VpnResumeParameters.EntryName))
            {
                Logger.LogInformation(
                    "************** PerformResumeActions: no in-memory connection parameters; using the saved parameters for the resume dial.");
                VPNTransportIKEV2.VpnResumeParameters = vpnResumeParameters!;
            }

            Logger.LogInformation(
                $"************** Check network stack readiness by attempting a status check of the vpn host '{host}'");
            var countValue = RegistrySettings.RetrieveGuardianUserSettings(Common.kServicePowerResumeReconnectAttempts);
            if (string.IsNullOrEmpty(countValue)) countValue = defaultRetries;
            var maxRetriesCount = int.Parse(countValue);

            // DNS pre-check with timeout -- avoids burning HTTP retries on unresolvable hosts
            var dnsReady = false;
            for (var dnsAttempt = 0; dnsAttempt < maxRetriesCount; dnsAttempt++)
            {
                if (ct.IsCancellationRequested)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during DNS readiness check.");
                    ResetStateIfStillResuming();
                    return;
                }

                try
                {
                    Logger.LogInformation($"DNS readiness check #{dnsAttempt + 1} for '{host}'...");
                    System.Net.Dns.GetHostAddressesAsync(host)
                        .WaitAsync(TimeSpan.FromSeconds(5), ct)
                        .GetAwaiter()
                        .GetResult();

                    Logger.LogInformation($"DNS resolved '{host}' successfully.");
                    dnsReady = true;
                    break;
                }
                catch (TimeoutException)
                {
                    if (ct.IsCancellationRequested)
                    {
                        Logger.LogInformation("*************** PerformResumeActions: Cancelled during DNS readiness check.");
                        ResetStateIfStillResuming();
                        return;
                    }

                    Logger.LogInformation($"DNS readiness check for '{host}' timed out.");
                }
                catch (OperationCanceledException)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during DNS readiness check.");
                    ResetStateIfStillResuming();
                    return;
                }
                catch (Exception ex)
                {
                    Logger.LogInformation($"DNS not ready for '{host}': {ex.Message}");
                }

                try { Task.Delay(3000, ct).Wait(ct); }
                catch (OperationCanceledException)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during DNS readiness wait.");
                    ResetStateIfStillResuming();
                    return;
                }
            }

            if (!dnsReady)
                Logger.LogInformation("************** DNS never resolved -- will attempt GetServerStatus/VPN connect anyway.");

            // Now do the HTTP host status check (should succeed quickly since DNS is resolved)
            var hostCheckAttempt = 0;
            var hostCheckRemaining = Math.Max(maxRetriesCount, 1);
            do
            {
                if (ct.IsCancellationRequested)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during host availability check.");
                    ResetStateIfStillResuming();
                    return;
                }

                hostCheckAttempt++;
                Logger.LogInformation(
                    $"Calling status of host '{host}' to verify if network is ready - retry # {hostCheckAttempt}");
                try
                {
                    errorResponse = GRDGateway.GetServerStatus(host).WaitAsync(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
                }
                catch (TimeoutException)
                {
                    Logger.LogInformation($"GetServerStatus for '{host}' timed out after 10 seconds.");
                    errorResponse = new ErrorResponse { IsError = true, Message = "GetServerStatus timed out" };
                }
                catch (OperationCanceledException)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during GetServerStatus.");
                    ResetStateIfStillResuming();
                    return;
                }

                Logger.LogInformation($"PerformResumeActions (waiting for host availability) GetServerStatus returned: {errorResponse}");
                if (!errorResponse.IsError)
                {
                    Logger.LogInformation(
                        $"************** PerformResumeActions - NO error returned from GetServerStatus. Response message = '{errorResponse.Message}', StatusCode={errorResponse.HttpResponse.StatusCode}");
                    break; // ok - not an error - so then let's break and try to connect
                }

                try { Task.Delay(3000, ct).Wait(ct); }
                catch (OperationCanceledException)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during host availability wait.");
                    ResetStateIfStillResuming();
                    return;
                }
            } while (--hostCheckRemaining != 0);

            // let's fall through and see if we can connect anyway
            // Let's reconnect
            var connectionAttemptCount = 0;
            do
            {
                if (ct.IsCancellationRequested)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled during VPN reconnect.");
                    ResetStateIfStillResuming();
                    return;
                }

                connectionAttemptCount++;
                Logger.LogInformation(
                    $" Calling VPNTransportIKEV2.PowerResumeVPNConnection... attempt #{connectionAttemptCount}");
                errorResponse = VPNTransportIKEV2.PowerResumeVPNConnection();

                if (ct.IsCancellationRequested)
                {
                    Logger.LogInformation("*************** PerformResumeActions: Cancelled after VPN reconnect attempt returned.");
                    ResetStateIfStillResuming();
                    return;
                }

                if (errorResponse.IsError)
                {
                    Logger.LogInformation($"*************** PowerResumeVPNConnection attempt failed: {errorResponse.Message}");
                    try { Task.Delay(3000, ct).Wait(ct); }
                    catch (OperationCanceledException)
                    {
                        Logger.LogInformation("*************** PerformResumeActions: Cancelled during VPN reconnect wait.");
                        ResetStateIfStillResuming();
                        return;
                    }
                }
            } while (connectionAttemptCount < maxRetriesCount && errorResponse.IsError);

            Logger.LogInformation(errorResponse.IsError
                ? "**************** PerformResumeActions failed!"
                : "**************** PerformResumeActions successful!");
        }

        ResetStateIfStillResuming();
    }

    /// <summary>
    /// Only reset state to Running if we're still in Resume.
    /// Avoids race where a cancelled resume overwrites a Suspend set by PerformSuspendActions.
    /// Uses Interlocked.CompareExchange for thread-safe atomic transition.
    /// </summary>
    private static void ResetStateIfStillResuming()
    {
        Interlocked.CompareExchange(ref _powerTransitionState,
            (int)Common.PowerTransitionStates.Running,
            (int)Common.PowerTransitionStates.Resume);
    }

    /// <summary>
    /// Fallback entry point for SCM power events (MainService.OnPowerEvent).
    /// Triggers the same suspend/resume state machine as client-forwarded events.
    /// </summary>
    public static void HandleScmPowerEvent(int powerBroadcastStatus)
    {
        // PowerBroadcastStatus enum values:
        // Suspend = 4, ResumeAutomatic = 18, ResumeSuspend = 7
        switch (powerBroadcastStatus)
        {
            case 4: // Suspend
                Logger.LogInformation("HandleScmPowerEvent: SCM Suspend received (fallback path).");
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Running)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Suspend;
                    PerformSuspendActions();
                }
                break;
            case 18: // ResumeAutomatic
                Logger.LogInformation("HandleScmPowerEvent: SCM ResumeAutomatic received (fallback path).");
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Suspend)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Resume;
                    PerformResumeActions();
                }
                break;
            case 7: // ResumeSuspend
                Logger.LogInformation("HandleScmPowerEvent: SCM ResumeSuspend received (fallback path).");
                if (CurrentPowerTransitionState == Common.PowerTransitionStates.Suspend)
                {
                    CurrentPowerTransitionState = Common.PowerTransitionStates.Resume;
                    PerformResumeActions();
                }
                break;
        }
    }

    public static void HandleSystemEventsFromclient(IGuardianNPContract.SystemEventType systemEventType, string serializedClientEventParameters)
    {
        switch (systemEventType)
        {
            case IGuardianNPContract.SystemEventType.NetworkChangeOnNetworkAddressChanged:
                Logger.LogInformation("Network address  changed");
                //NetworkChangeOnNetworkAddressChanged("Client_NetworkAddressChangedEvent", EventArgs.Empty);
                break;
            case IGuardianNPContract.SystemEventType.NetworkChangeOnNetworkAvailabilityChanged:
                var networkAvailabilityEventArg = JsonSerializer.Deserialize(serializedClientEventParameters, NetworkAvailabilityEventArgsContext.Default.NetworkAvailabilityEventArgs);
                if (networkAvailabilityEventArg is null)
                {
                    Logger.LogWarning("Network availability changed: client sent no event data; ignoring");
                    break;
                }
                Logger.LogInformation($"Network availability changed: {networkAvailabilityEventArg.IsAvailable}");
                NetworkChangeOnNetworkAvailabilityChanged("ClientSentEvent", networkAvailabilityEventArg);
                break;
            case IGuardianNPContract.SystemEventType.PowerModeChangeEvent:
                var powerModeChangeEventArg = JsonSerializer.Deserialize<PowerModeChangedEventArgs>(serializedClientEventParameters, PowerModeChangedEventArgsContext.Default.PowerModeChangedEventArgs);
                if (powerModeChangeEventArg is null)
                {
                    Logger.LogWarning("Client PowerModeChangedEvent: client sent no event data; ignoring");
                    break;
                }
                Logger.LogInformation($"Client PowerModeChangedEvent: {powerModeChangeEventArg.Mode}");
                SystemEventsOnPowerModeChanged("Client_PowerModeChangeEvent", powerModeChangeEventArg);
                break;
            case IGuardianNPContract.SystemEventType.PowerChangeNotifyNotificationEvent:
                var (context, powerNotificationType, settings) = JsonSerializer.Deserialize(serializedClientEventParameters, PowerChangeNotifyTupleContext.Default.TupleInt32UInt32Int32)!;
                Logger.LogInformation($"Client PowerChangeNotify event: Context:{context}, powerNotificationType:{powerNotificationType}, Settings: {settings}");
                PowerChangeNotifyCallbackRoutine(new IntPtr(context), powerNotificationType, new IntPtr(settings));
                break;
            default:
                Logger.LogWarning($"Unknown event type: {systemEventType}");
                break;
        }
    }
}