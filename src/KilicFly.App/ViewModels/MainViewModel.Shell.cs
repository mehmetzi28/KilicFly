using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KilicFly.App.ViewModels;

/// <summary>What surrounds the tabs: the top bar, the flight bar at the bottom, and the cards over the window.</summary>
public sealed partial class MainViewModel
{
    [ObservableProperty] private string _rankLine = "";
    [ObservableProperty] private string _lastMessage = "";

    /// <summary>The flight bar is open: live numbers during a flight, and the messages.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FlightBarButton))] private bool _flightBarOpen;
    public string FlightBarButton => FlightBarOpen ? "Hide" : FlightActive ? "Show flight data" : "Messages";

    [ObservableProperty] private bool _freeFlightOpen;
    [ObservableProperty] private bool _optionsOpen;
    /// <summary>The latest message since a card opened, shown on the card because it covers the flight bar.</summary>
    [ObservableProperty] private string _cardMessage = "";

    [RelayCommand]
    private void ToggleFlightBar() => FlightBarOpen = !FlightBarOpen;

    private bool CanOpenFreeFlight() => Ready && !FlightActive;

    [RelayCommand(CanExecute = nameof(CanOpenFreeFlight))]
    private void OpenFreeFlight()
    {
        CloseCard();
        CardMessage = "";
        if (Departure.Trim().Length == 0) Departure = CurrentAirport;
        FreeFlightOpen = true;
    }

    [RelayCommand]
    private void OpenOptions()
    {
        CardMessage = "";
        RefreshConnector();
        OptionsOpen = true;
    }

    [RelayCommand]
    private void CloseCard() => FreeFlightOpen = OptionsOpen = AirlineOpen = false;

    partial void OnFlightActiveChanged(bool value)
    {
        NotifyHangarCommands();
        FlightBarOpen = value;
        if (value) CloseCard();
        OnPropertyChanged(nameof(FlightBarButton));
        OpenFreeFlightCommand.NotifyCanExecuteChanged();
        OpenAirlineFlightsCommand.NotifyCanExecuteChanged();
        ShowSelection();
    }

    partial void OnReadyChanged(bool value)
    {
        NotifyHangarCommands();
        OpenFreeFlightCommand.NotifyCanExecuteChanged();
        OpenAirlineFlightsCommand.NotifyCanExecuteChanged();
    }
}
