using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Shapes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Windows.ApplicationModel.Resources;
using OfflineInsiderEnrollUI.Dialogs;
using Windows.Storage;
using Windows.System;

namespace OfflineInsiderEnrollUI.Pages;

public sealed partial class HomePage : Page
{
    private static bool _restartRequired;
    private readonly ResourceLoader _resources = new();
    private InsiderStatus? _status;
    private bool _busy;
    private bool? _wideChannels;
    private InsiderChannel? _selected;
    private InsiderChannel? _paintedSelection;
    private readonly ChannelRow[] _channels;
    private const string FlightCacheKey = "InsiderFlightHubCacheV1";
    private readonly DispatcherTimer _flightTimer = new() { Interval = TimeSpan.FromMinutes(10) };
    private CancellationTokenSource? _flightLifetime;
    private CancellationTokenSource? _fetchOwner;
    private FlightHubSnapshot? _flights;
    private bool _usingCachedFlights;

    private sealed record ChannelRow(InsiderChannel Kind, SettingsCard Card, TextBlock Title, TextBlock Detail, TextBlock Build);

    public HomePage()
    {
        InitializeComponent();
        _channels =
        [
            new(InsiderChannel.Experimental, ExperimentalCard, ExperimentalTitle, ExperimentalDetail, ExperimentalBuild),
            new(InsiderChannel.Beta, BetaCard, BetaTitle, BetaDetail, BetaBuild),
            new(InsiderChannel.ReleasePreview, ReleaseCard, ReleaseTitle, ReleaseDetail, ReleaseBuild),
            new(InsiderChannel.Future, FutureCard, FutureTitle, FutureDetail, FutureBuild)
        ];
        foreach (var source in new[] { SelectedCardFill, SelectedCardHover, SelectedCardPressed, SelectedCardText })
            source.RegisterPropertyChangedCallback(Shape.FillProperty, (_, _) =>
                DispatcherQueue.TryEnqueue(() => ApplySelectionBrushes(force: true)));
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        foreach (var row in _channels) row.Title.Text = ChannelName(row.Kind);
        try
        {
            _flights = FlightHubService.Restore(ApplicationData.Current.LocalSettings.Values[FlightCacheKey] as string);
            _usingCachedFlights = _flights is not null;
        }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.Message); }

        _flightTimer.Tick += async (_, _) => await RefreshFlightsAsync();
        Loaded += async (_, _) =>
        {
            _flightLifetime ??= new CancellationTokenSource();
            _flightTimer.Start();
            RenderFlightBuilds();
            await Task.WhenAll(RefreshAsync(), RefreshFlightsAsync());
        };
        Unloaded += (_, _) =>
        {
            _flightTimer.Stop();
            var lifetime = _flightLifetime;
            _flightLifetime = null;
            lifetime?.Cancel();
            lifetime?.Dispose();
        };
    }

    private string Text(string key) => _resources.GetString(key);


    private void ChannelGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FutureCard is null) return;
        bool wide = e.NewSize.Width >= 620;
        if (_wideChannels == wide) return;
        _wideChannels = wide;
        SecondChannelColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ChannelGrid.ColumnSpacing = wide ? 10 : 0;
        Grid.SetRow(BetaCard, wide ? 0 : 1);
        Grid.SetColumn(BetaCard, wide ? 1 : 0);
        Grid.SetRow(ReleaseCard, wide ? 1 : 2);
        Grid.SetRow(FutureCard, wide ? 1 : 3);
        Grid.SetColumn(FutureCard, wide ? 1 : 0);
        ExperimentalCard.Margin = BetaCard.Margin = new Thickness(0, 0, 0, 8);
        ReleaseCard.Margin = wide ? new Thickness(0) : new Thickness(0, 0, 0, 8);
    }


    private string ChannelName(InsiderChannel channel) => Text(channel switch
    {
        InsiderChannel.Future => "FutureChannel",
        InsiderChannel.Experimental => _status?.Is26H1 == true ? "Experimental26H1" : "ExperimentalChannel",
        InsiderChannel.Beta => _status?.Is26H1 == true ? "Beta26H1" : "BetaChannel",
        _ => "ReleaseChannel"
    });

    private void RenderStatus()
    {
        if (_status is not { } status) return;
        string version = status.Version.Length == 0 ? "" : $" {status.Version}";
        WindowsBuildText.Text = $"Windows{version} · {status.Build}.{status.Revision}";
        StatusBar.IsOpen = !status.IsSupported || status.IsManaged;
        StatusBar.Severity = InfoBarSeverity.Warning;
        StatusBar.Message = !status.IsSupported ? Text("InsiderUnsupported")
            : status.IsManaged ? Text("InsiderManaged") : "";
        StatusText.Text = !status.IsEnrolled ? Text("InsiderNotEnrolled")
            : string.Format(Text("InsiderEnrolled"), status.Channel is { } channel ? ChannelName(channel) : status.Branch);
        FlightSigningText.Text = Text(status.FlightSigning switch
        {
            FlightSigningStatus.Enabled => "InsiderSigningOn",
            FlightSigningStatus.Disabled => "InsiderSigningOff",
            FlightSigningStatus.RequiresAdministrator => "InsiderSigningRequiresAdministrator",
            _ => "InsiderSigningUnknown"
        });

        if (_selected is not { } pending || !InsiderEnrollService.CanSelect(pending, status))
            _selected = status.IsEnrolled ? status.Channel : null;
        foreach (var row in _channels)
        {
            row.Title.Text = ChannelName(row.Kind);
            bool allowed = InsiderEnrollService.CanSelect(row.Kind, status);
            row.Detail.Text = Text(allowed ? DescriptionKey(row.Kind, status.Is26H1) : "InsiderChannelUnavailable");
            AutomationProperties.SetName(row.Card, row.Title.Text);
            AutomationProperties.SetHelpText(row.Card, row.Detail.Text);
        }
        RenderFlightBuilds();
        RebootInfoBar.IsOpen = _restartRequired;
    }

    private static string DescriptionKey(InsiderChannel channel, bool is26H1) => channel switch
    {
        InsiderChannel.Experimental => is26H1 ? "Experimental26H1DetailText" : "ExperimentalDetailText",
        InsiderChannel.Beta => is26H1 ? "Beta26H1DetailText" : "BetaDetailText",
        InsiderChannel.ReleasePreview => "ReleaseDetailText",
        _ => "FutureDetailText"
    };

    private void RenderCommands()
    {
        BusyRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        BusyRing.IsActive = _busy;
        RefreshButton.IsEnabled = !_busy;
        AutomationProperties.SetName(RefreshButton, Text("InsiderRefreshAccessible"));
        var selection = _selected;
        bool enrolled = _status?.IsEnrolled == true;
        UnenrollButton.Visibility = enrolled ? Visibility.Visible : Visibility.Collapsed;
        bool allowed = !_busy && _status is { IsManaged: false, IsSupported: true };
        UnenrollButton.IsEnabled = allowed && enrolled;
        EnrollButton.Content = Text(enrolled ? "InsiderSwitchAction" : "InsiderJoinLabel");

        foreach (var row in _channels)
        {
            row.Card.IsEnabled = allowed && _status is { } status && InsiderEnrollService.CanSelect(row.Kind, status);
            AutomationProperties.SetItemStatus(row.Card, selection == row.Kind ? Text("InsiderCardSelected") : "");
        }

        ApplySelectionBrushes();

        EnrollButton.IsEnabled = allowed && selection is { } choice && _status is { } state &&
            InsiderEnrollService.CanSelect(choice, state) && (!enrolled || state.Channel != choice);
        SelectionSummary.Text = selection is { } option
            ? string.Format(Text(enrolled && _status?.Channel == option ? "InsiderCurrentSummary" : "InsiderSelectionSummary"), ChannelName(option))
            : Text("InsiderSelectionPromptLabel");
    }

    private void ApplySelectionBrushes(bool force = false)
    {
        if (!force && _selected == _paintedSelection) return;
        _paintedSelection = _selected;
        foreach (var row in _channels)
        {
            var card = row.Card;
            if (_selected == row.Kind)
            {
                // Brushes are shareable. Don't attach a shared ResourceDictionary to UI elements.
                card.Background = SelectedCardFill.Fill;
                card.BorderBrush = SelectedCardFill.Fill;
                card.Foreground = SelectedCardText.Fill;
                row.Title.Foreground = row.Detail.Foreground = row.Build.Foreground = SelectedCardText.Fill;
                card.Resources["SettingsCardBackgroundPointerOver"] = SelectedCardHover.Fill;
                card.Resources["SettingsCardBackgroundPressed"] = SelectedCardPressed.Fill;
                card.Resources["SettingsCardForegroundPointerOver"] = SelectedCardText.Fill;
                card.Resources["SettingsCardForegroundPressed"] = SelectedCardText.Fill;
            }
            else
            {
                card.ClearValue(Control.BackgroundProperty);
                card.ClearValue(Control.BorderBrushProperty);
                card.ClearValue(Control.ForegroundProperty);
                row.Title.ClearValue(TextBlock.ForegroundProperty);
                row.Detail.ClearValue(TextBlock.ForegroundProperty);
                row.Build.ClearValue(TextBlock.ForegroundProperty);
                card.Resources.Remove("SettingsCardBackgroundPointerOver");
                card.Resources.Remove("SettingsCardBackgroundPressed");
                card.Resources.Remove("SettingsCardForegroundPointerOver");
                card.Resources.Remove("SettingsCardForegroundPressed");
            }
        }
    }


    private void ChannelCard_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not SettingsCard { IsEnabled: true } card) return;
        foreach (var row in _channels)
        {
            if (!ReferenceEquals(row.Card, card)) continue;
            _selected = row.Kind;
            RenderCommands();
            return;
        }
    }

    private async Task RefreshFlightsAsync()
    {
        if (_flightLifetime is not { } lifetime || ReferenceEquals(_fetchOwner, lifetime)) return;
        _fetchOwner = lifetime;
        var token = lifetime.Token;
        RenderFlightBuilds();
        try
        {
            var data = await FlightHubService.FetchAsync(token);
            if (!ReferenceEquals(_flightLifetime, lifetime)) return;
            _flights = data;
            _usingCachedFlights = false;
            try { ApplicationData.Current.LocalSettings.Values[FlightCacheKey] = FlightHubService.Store(data); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.Message); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ReferenceEquals(_flightLifetime, lifetime)) _usingCachedFlights = true;
            System.Diagnostics.Debug.WriteLine(error.Message);
        }
        finally
        {
            if (ReferenceEquals(_fetchOwner, lifetime)) _fetchOwner = null;
            if (ReferenceEquals(_flightLifetime, lifetime)) RenderFlightBuilds();
        }
    }

    private void RenderFlightBuilds()
    {
        bool loading = _fetchOwner is not null && ReferenceEquals(_fetchOwner, _flightLifetime);
        foreach (var row in _channels)
        {
            PublishedFlight? flight = _flights is { } snapshot && _status is { } system
                ? FlightHubService.ForDevice(snapshot, row.Kind, system.Build) : null;
            row.Build.Text = flight is not null ? flight.Build
                : Text(loading ? "InsiderBuildLoading" : "InsiderBuildNotListed");
            if (flight is not null)
                AutomationProperties.SetHelpText(row.Card, row.Detail.Text + " " +
                    string.Format(Text("InsiderBuildAnnouncement"), flight.Build));
        }

        FlightDataStatus.Text = _flights is { } data
            ? string.Format(Text(_usingCachedFlights ? "InsiderBuildCached" : "InsiderBuildChecked"),
                data.CheckedAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture))
            : Text(loading ? "InsiderBuildChecking" : "InsiderBuildUnavailable");
    }


    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        RenderCommands();
        try
        {
            _status = await InsiderEnrollService.ReadAsync();
            if (IsLoaded) RenderStatus();
        }
        catch (Exception error)
        {
            _status = null;
            if (IsLoaded)
            {
                StatusText.Text = Text("InsiderReadError");
                WindowsBuildText.Text = FlightSigningText.Text = "";
                StatusBar.IsOpen = true;
                StatusBar.Severity = InfoBarSeverity.Error;
                StatusBar.Message = $"{Text("InsiderReadError")} ({error.GetType().Name})";
            }
        }
        finally
        {
            _busy = false;
            if (IsLoaded) RenderCommands();
        }
    }


    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Task.WhenAll(RefreshAsync(), RefreshFlightsAsync());

    private async void Enroll_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } choice && EnrollButton.IsEnabled)
            await ChangeEnrollmentAsync(choice, new ConfirmEnrollDialog(ChannelName(choice)));
    }

    private async void Unenroll_Click(object sender, RoutedEventArgs e)
    {
        if (UnenrollButton.IsEnabled)
            await ChangeEnrollmentAsync(null, new ConfirmUnenrollDialog());
    }

    private async Task ChangeEnrollmentAsync(InsiderChannel? channel, ContentDialog confirmation)
    {
        if (_busy || XamlRoot is not { } root) return;
        _busy = true;
        RenderCommands();
        try
        {
            confirmation.XamlRoot = root;
            if (await confirmation.ShowAsync() != ContentDialogResult.Primary || !IsLoaded) return;
            await InsiderEnrollService.ApplyAsync(channel);
            _restartRequired = true;
            _selected = null;
            _status = await InsiderEnrollService.ReadAsync();
            if (IsLoaded)
            {
                RenderStatus();
                ContentDialog result = channel is null ? new UnenrollSuccessDialog(true) : new EnrollSuccessDialog(true);
                result.XamlRoot = root;
                await result.ShowAsync();
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { /* UAC was declined. */ }
        catch (Exception error)
        {
            if (IsLoaded) await new ErrorDialog(error.Message) { XamlRoot = root }.ShowAsync();
        }
        finally
        {
            _busy = false;
            if (IsLoaded) RenderCommands();
        }
    }

    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || XamlRoot is not { } root) return;
        try
        {
            if (await new ConfirmRebootDialog { XamlRoot = root }.ShowAsync() == ContentDialogResult.Primary)
                InsiderEnrollService.Restart();
        }
        catch (Exception error)
        {
            await new ErrorDialog(error.Message) { XamlRoot = root }.ShowAsync();
        }
    }

    private async void OpenDiagnostics_Click(object sender, RoutedEventArgs e) =>
        await Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-feedback"));
}
