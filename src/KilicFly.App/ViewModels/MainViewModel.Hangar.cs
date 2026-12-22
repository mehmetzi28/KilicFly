using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KilicFly.Core;
using KilicFly.Data;

namespace KilicFly.App.ViewModels;

/// <summary>The Hangar tab: your aircraft, the license steps that filter the catalog, and the photo credits.</summary>
public sealed partial class MainViewModel
{
    private const int SideCount = 2; // aircraft shown beside the one in use; the others go in a grid below

    [ObservableProperty] private FleetRow? _leadAircraft;
    public ObservableCollection<FleetRow> SideAircraft { get; } = [];
    public ObservableCollection<FleetRow> MoreAircraft { get; } = [];
    [ObservableProperty] private string _leadStatus = "";

    private List<CatalogRow> _allTypes = [];
    [ObservableProperty] private LicenseRow? _selectedLicense;
    private string _licenseCode = "";
    private bool _fillingLicenses;
    [ObservableProperty] private bool _licenseLocked;
    [ObservableProperty] private string _licenseText = "";

    partial void OnSelectedLicenseChanged(LicenseRow? value)
    {
        if (_fillingLicenses || value is null) return;
        _licenseCode = value.Code;
        ShowCatalog();
    }

    private void RefreshHangar()
    {
        Fleet.Clear();
        foreach (var a in _hangar.Fleet(_pilotId)) { a.CostFactor = _mode.CostFactor; Fleet.Add(a); }
        _activeAircraft = Fleet.FirstOrDefault(a => a.IsActive);
        AircraftText = _activeAircraft?.Summary ?? "None yet: rent or buy one in the Hangar tab";

        // The aircraft in use leads; without one, the first that you have.
        LeadAircraft = _activeAircraft ?? Fleet.FirstOrDefault();
        LeadStatus = LeadAircraft switch
        {
            null => "",
            { IsActive: true } a when a.LocationIcao.Equals(CurrentAirport, StringComparison.OrdinalIgnoreCase) => $"In use. It is with you at {a.LocationIcao}.",
            { IsActive: true } a => $"In use. It is at {a.LocationIcao}, and you are at {CurrentAirport}.",
            { HasCrew: true } a => $"{a.CrewText}, at {a.LocationIcao}.",
            { } a => $"Not in use. It is at {a.LocationIcao}.",
        };
        var others = Fleet.Where(a => !ReferenceEquals(a, LeadAircraft)).ToList();
        SideAircraft.Clear();
        foreach (var a in others.Take(SideCount)) SideAircraft.Add(a);
        MoreAircraft.Clear();
        foreach (var a in others.Skip(SideCount)) MoreAircraft.Add(a);

        Standings.Clear();
        foreach (var r in _reputation.All(_pilotId)) Standings.Add(r);

        var pilot = _db.GetPilot(_pilotId);
        var licenses = _hangar.Licenses(_pilotId);
        _allTypes = [.. _hangar.Catalog()];
        foreach (var t in _allTypes)
        {
            var license = licenses.FirstOrDefault(l => l.Code == t.License);
            t.CostFactor = _mode.CostFactor;
            t.LicenseHeld = license is { Held: true };
            t.LicenseName = license?.Title.ToLowerInvariant() ?? t.License;
            t.Cash = pilot?.Cash ?? 0;
        }
        if (_licenseCode.Length == 0) _licenseCode = _activeAircraft?.License ?? "SEP";
        _fillingLicenses = true;
        LicenseList.Clear();
        foreach (var l in licenses)
        {
            l.AircraftCount = _allTypes.Count(t => t.License == l.Code);
            l.MissingText = l.Missing(Ranks.For(pilot?.Xp ?? 0).Number, pilot?.TotalHours ?? 0, pilot?.Cash ?? 0);
            LicenseList.Add(l);
        }
        SelectedLicense = LicenseList.FirstOrDefault(l => l.Code == _licenseCode) ?? LicenseList.FirstOrDefault();
        _fillingLicenses = false;
        HangarTitle = $"Rent or buy at {CurrentAirport}";
        ShowCatalog();
    }

    private void ShowCatalog()
    {
        Catalog.Clear();
        foreach (var t in _allTypes.Where(t => t.License == SelectedLicense?.Code)) Catalog.Add(t);
        LicenseLocked = SelectedLicense is { Held: false };
        LicenseText = SelectedLicense is not { Held: false } l ? ""
            : l.MissingText.Length > 0 ? $"{l.Title} aircraft are locked. {l.MissingText}"
            : $"{l.Title} aircraft are locked, but you qualify for the training.";
        TrainLicenseCommand.NotifyCanExecuteChanged();
    }

    // ---------- photo credits ----------

    private IReadOnlyList<PhotoCredit>? _credits;

    /// <summary>Author, source page and license of every aircraft photo.</summary>
    public IReadOnlyList<PhotoCredit> Credits => _credits ??= LoadCredits();
    public string CreditsTitle => $"Photo credits ({Credits.Count} photos)";

    private static IReadOnlyList<PhotoCredit> LoadCredits()
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Aircraft/credits.json")).Stream;
        using var reader = new StreamReader(stream);
        return PhotoCredits.Parse(reader.ReadToEnd());
    }

    [RelayCommand]
    private void OpenLink(string? url)
    {
        if (url is null || !url.StartsWith("https://", StringComparison.Ordinal)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AddLog($"Couldn't open the browser: {ex.Message}"); }
    }
}
