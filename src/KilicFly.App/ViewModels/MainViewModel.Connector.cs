using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KilicFly.Core.Connector;

namespace KilicFly.App.ViewModels;

/// <summary>
/// The MSFS 2024 tablet connector. MSFS 2024 accepts a plan over SimConnect without an error and then does nothing
/// with it, so KilicFly has its own app on the sim's tablet, which loads the plan and reports what the sim shows.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly ConnectorServer _connector = new();
    private string _simName = "";

    [ObservableProperty] private string _connectorStatus = "";
    [ObservableProperty] private string _connectorButton = "Install";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(InstallConnectorCommand))] private bool _connectorCanInstall;

    /// <summary>MSFS 2020 reports itself as KittyHawk. It has no such tablet, and takes plans over SimConnect.</summary>
    private bool IsMsfs2020 => IsConnected && _simName.Contains("KittyHawk", StringComparison.OrdinalIgnoreCase);

    private static string? Community() => ConnectorPackage.FindCommunityFolder(ConnectorPackage.SettingsFiles(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));

    private static bool ConnectorInstalled => Community() is { } c && ConnectorPackage.InstalledVersion(c) is not null;

    private void StartConnector()
    {
        _connector.Finished += (route, result) => _ui.InvokeAsync(() => ReportPlan(route, result));
        if (!_connector.Start())
            AddLog("The MSFS tablet connector couldn't start. Is KilicFly already running? Close the other one and start this one again.");
        // An installed connector follows KilicFly's own updates. The first install is the pilot's choice.
        if (Community() is { } c && ConnectorPackage.InstalledVersion(c) is { } v && v != ConnectorPackage.Version)
            InstallConnector();
        RefreshConnector();
    }

    private void RefreshConnector()
    {
        var community = Community();
        var version = community is null ? null : ConnectorPackage.InstalledVersion(community);
        ConnectorCanInstall = community is not null;
        ConnectorButton = version is null ? "Install" : "Reinstall";
        ConnectorStatus =
            _connector.TabletConnected ? "Connected to the MSFS tablet. Send plan loads your route there."
            : version is not null ? "Installed. It connects when you are in an aircraft. If you just installed it, restart MSFS first."
            : community is not null ? "Not installed. MSFS 2024 needs it to receive flight plans from KilicFly."
            : "MSFS 2024 wasn't found on this PC. MSFS 2020 doesn't need this.";
    }

    [RelayCommand(CanExecute = nameof(ConnectorCanInstall))]
    private void InstallConnector()
    {
        if (Community() is not { } community) { RefreshConnector(); return; }
        try
        {
            ConnectorPackage.Install(community);
            AddLog($"Tablet connector {ConnectorPackage.Version} installed. {(IsConnected ? "Restart MSFS" : "Start MSFS")} to use it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddLog($"Couldn't install the tablet connector: {ex.Message} Close MSFS and try again.");
        }
        RefreshConnector();
    }

    /// <summary>Hands a plan to the tablet app. False when it isn't installed, so SimConnect is all there is.</summary>
    private bool OfferToTablet(string path)
    {
        if (IsMsfs2020 || (!_connector.TabletConnected && !ConnectorInstalled)) return false;
        PlanRoute route;
        try { route = PlanRoute.FromPln(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            AddLog($"Couldn't read the flight plan: {ex.Message}");
            return true;
        }
        _connector.Offer(route);
        AddLog(_connector.TabletConnected
            ? $"Sending {route.Title} to the MSFS tablet\u2026"
            : $"{route.Title} is ready. It loads when you are in the aircraft in MSFS. Keep KilicFly open.");
        return true;
    }

    private void ReportPlan(PlanRoute route, PlanResult r)
    {
        if (r.Tablet != "loaded")
        {
            AddLog($"\u26a0 MSFS didn't take the plan {route.Title}{(string.IsNullOrEmpty(r.Error) ? "" : $" ({r.Error})")}. " +
                   $"Open the .PLN yourself in the tablet's flight planner: {PlansFolder()}");
            return;
        }
        if (r.Unknown is { Count: > 0 } u)
            AddLog($"MSFS doesn't know {string.Join(", ", u)}: placed by coordinates instead.");
        var gps = r.Avionics switch
        {
            "loaded" => "The aircraft's GPS has it too.",
            "sent" => "Also sent to the aircraft's GPS, which didn't confirm it: check there, and accept the route if it asks.",
            _ => "The aircraft's GPS didn't take it: use Send to avionics on the tablet, or enter it by hand.",
        };
        var atc = r.Atc switch { "loaded" => " Filed with ATC.", "sent" => " Sent to ATC.", "failed" => " ATC didn't take it.", _ => "" };
        AddLog($"\u2713 {route.Title} is in the MSFS tablet's flight planner. {gps}{atc}");
    }
}
