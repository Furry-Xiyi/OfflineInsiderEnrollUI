using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.Resources;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Windows.Services.Store;

namespace OfflineInsiderEnrollUI.Pages;

public sealed partial class SettingsPage
{
    // The offer token is the Product ID defined in Partner Center, not the generated Store ID.
    private const string SupporterProductId = "supporter-badge";
    private StoreContext? _supporterStore;
    private StoreProduct? _supporterProduct;
    private bool _supporterBusy;
    private bool _supporterCardLoaded;
    private bool _supporterLicenseRefreshPending;
    private DispatcherQueueTimer? _supporterLicenseTimer;
    private StoreContext? _supporterObservedStore;
    private bool _isSupporter;
    private bool _supporterBrushObserved;
    private object _supporterDefaultHeader = string.Empty;
    private object _supporterDefaultDescription = string.Empty;

    private async void SupporterCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_supporterBrushObserved)
        {
            _supporterBrushObserved = true;
            _supporterDefaultHeader = SupporterCard.Header ?? string.Empty;
            _supporterDefaultDescription = SupporterCard.Description ?? string.Empty;
            SupporterOwnedBrush.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Shapes.Shape.FillProperty,
                (_, _) =>
                {
                    if (_isSupporter) SupporterHeaderIcon.Foreground = SupporterOwnedBrush.Fill;
                });
        }
        if (_supporterCardLoaded) return;
        _supporterCardLoaded = true;
        MainWindow.Instance.Activated += SupporterWindow_Activated;
        _supporterLicenseTimer = DispatcherQueue.CreateTimer();
        _supporterLicenseTimer.Interval = TimeSpan.FromSeconds(15);
        _supporterLicenseTimer.Tick += SupporterLicenseTimer_Tick;
        UpdateSupporterLicenseTimer();
        await RefreshSupporterAsync(silent: true);
    }

    private void SupporterCard_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!_supporterCardLoaded) return;
        _supporterCardLoaded = false;
        _supporterLicenseRefreshPending = false;
        MainWindow.Instance.Activated -= SupporterWindow_Activated;
        if (_supporterLicenseTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= SupporterLicenseTimer_Tick;
            _supporterLicenseTimer = null;
        }
        if (_supporterObservedStore is { } store)
        {
            _supporterObservedStore = null;
            try { store.OfflineLicensesChanged -= SupporterLicensesChanged; }
            catch (Exception error) { Debug.WriteLine($"Supporter license unsubscribe: {error}"); }
        }
    }

    private void SupporterLicensesChanged(StoreContext sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_supporterCardLoaded) RequestSupporterLicenseRefresh();
        });
    }

    private void SupporterWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
            RequestSupporterLicenseRefresh();
    }

    private void SupporterLicenseTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_supporterCardLoaded && !_isSupporter && !_supporterBusy)
            RequestSupporterLicenseRefresh();
    }

    private void RequestSupporterLicenseRefresh()
    {
        if (!_supporterCardLoaded) return;
        if (_supporterBusy)
        {
            _supporterLicenseRefreshPending = true;
            return;
        }

        _ = RefreshSupporterAsync(silent: true, licenseOnly: true);
    }

    private void UpdateSupporterLicenseTimer()
    {
        if (_supporterLicenseTimer is not { } timer) return;
        if (_isSupporter) timer.Stop();
        else if (!timer.IsRunning) timer.Start();
    }

    private void FinishSupporterOperation()
    {
        SetSupporterBusy(false);
        UpdateSupporterLicenseTimer();
        if (!_supporterLicenseRefreshPending) return;
        _supporterLicenseRefreshPending = false;
        DispatcherQueue.TryEnqueue(RequestSupporterLicenseRefresh);
    }

    private async void SupporterButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_supporterCardLoaded || _supporterBusy || _isSupporter) return;
        SetSupporterBusy(true);
        try
        {
            var store = GetSupporterStore();
            if (await ReadSupporterLicenseAsync(store))
            {
                SetSupporterStatus(null);
                return;
            }

            _supporterProduct ??= await FindSupporterOfferAsync(store);
            if (!_supporterCardLoaded) return;
            if (_supporterProduct is not { } product)
            {
                SetSupporterStatus("SupporterUnavailable");
                return;
            }

            var result = await product.RequestPurchaseAsync();
            if (result.Status == StorePurchaseStatus.NotPurchased)
            {
                SetSupporterStatus(result.ExtendedError is null || IsSupporterPurchaseCanceled(result.ExtendedError)
                    ? "SupporterCanceled" : "SupporterPurchaseFailed");
                return;
            }
            if (result.Status is not (StorePurchaseStatus.Succeeded or StorePurchaseStatus.AlreadyPurchased))
            {
                Debug.WriteLine($"Supporter purchase: {result.Status}; {result.ExtendedError}");
                SetSupporterStatus("SupporterPurchaseFailed");
                return;
            }

            // Like Markdown Editor, wait for the actual Store license after checkout.
            for (var attempt = 0; attempt < 3 && _supporterCardLoaded; attempt++)
            {
                if (attempt > 0) await Task.Delay(600);
                if (!_supporterCardLoaded) break;
                try
                {
                    if (await ReadSupporterLicenseAsync(store))
                    {
                        SetSupporterStatus(null);
                        return;
                    }
                }
                catch (Exception error) { Debug.WriteLine($"Supporter purchase license: {error}"); }
            }
            SetSupporterStatus("SupporterLicensePending");
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Supporter purchase: {error}");
            SetSupporterStatus(IsSupporterPurchaseCanceled(error) ? "SupporterCanceled" : "SupporterPurchaseFailed");
        }
        finally
        {
            FinishSupporterOperation();
        }
    }

    private static bool IsSupporterPurchaseCanceled(Exception error) =>
        error is OperationCanceledException ||
        error.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004);

    private StoreContext GetSupporterStore()
    {
        if (_supporterStore is null)
        {
            var context = StoreContext.GetDefault();
            WinRT.Interop.InitializeWithWindow.Initialize(context,
                WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance));
            _supporterStore = context;
        }

        if (_supporterObservedStore is null)
        {
            try
            {
                _supporterStore.OfflineLicensesChanged += SupporterLicensesChanged;
                _supporterObservedStore = _supporterStore;
            }
            catch (Exception error) { Debug.WriteLine($"Supporter license subscribe: {error}"); }
        }
        return _supporterStore;
    }

    private async Task<bool> ReadSupporterLicenseAsync(StoreContext store)
    {
        var license = await store.GetAppLicenseAsync();
        _isSupporter = license.AddOnLicenses.Values.Any(item =>
            item.IsActive && string.Equals(item.InAppOfferToken, SupporterProductId, StringComparison.Ordinal));
        if (_isSupporter) _supporterProduct = null;
        return _isSupporter;
    }

    private static async Task<StoreProduct?> FindSupporterOfferAsync(StoreContext store)
    {
        var catalog = await store.GetAssociatedStoreProductsAsync(new[] { "Durable" });
        if (catalog.ExtendedError is not null) throw catalog.ExtendedError;
        return catalog.Products.Values.FirstOrDefault(product =>
            product.ProductKind == "Durable" && string.Equals(product.InAppOfferToken,
                SupporterProductId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(product.Price.FormattedPrice));
    }


    private async Task RefreshSupporterAsync(bool silent = false, bool licenseOnly = false)
    {
        if (!_supporterCardLoaded) return;
        if (_supporterBusy)
        {
            if (silent) _supporterLicenseRefreshPending = true;
            return;
        }

        SetSupporterBusy(true, showStatus: !silent, updateControls: !licenseOnly);
        var wasSupporter = _isSupporter;
        try
        {
            var store = GetSupporterStore();
            if (!await ReadSupporterLicenseAsync(store) &&
                _supporterProduct is null && (!licenseOnly || wasSupporter))
                _supporterProduct = await FindSupporterOfferAsync(store);


            if (!licenseOnly || _isSupporter != wasSupporter)
                SetSupporterStatus(silent || _isSupporter || _supporterProduct is not null ? null : "SupporterUnavailable");
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Supporter refresh: {error}");
            if (!licenseOnly || _isSupporter != wasSupporter)
                SetSupporterStatus(silent || _isSupporter ? null : "SupporterUnavailable");
        }
        finally
        {
            FinishSupporterOperation();
        }
    }

    private void SetSupporterBusy(bool busy, bool showStatus = true, bool updateControls = true)
    {
        _supporterBusy = busy;
        if (!_supporterCardLoaded) return;
        if (!updateControls)
        {
            SupporterButton.IsEnabled = !busy && !_isSupporter;
            return;
        }

        var resources = new ResourceLoader();
        SupporterCard.Header = _isSupporter ? resources.GetString("SupporterOwnedTitle") : _supporterDefaultHeader;
        SupporterCard.Description = _isSupporter ? resources.GetString("SupporterOwnedDescription") : _supporterDefaultDescription;
        SupporterHeaderIcon.Glyph = _isSupporter ? "\uE735" : "\uE734";
        if (_isSupporter)
            SupporterHeaderIcon.Foreground = SupporterOwnedBrush.Fill;
        else
            SupporterHeaderIcon.ClearValue(Microsoft.UI.Xaml.Controls.IconElement.ForegroundProperty);

        SupporterButton.Visibility = _isSupporter ? Visibility.Collapsed : Visibility.Visible;
        SupporterButton.IsEnabled = !busy && !_isSupporter;
        if (busy && showStatus) SetSupporterStatus("SupporterLoading");
    }

    private void SetSupporterStatus(string? key)
    {
        if (!_supporterCardLoaded) return;
        var resources = new ResourceLoader();
        SupporterStatus.Text = _isSupporter ? string.Empty
            : key is not null ? resources.GetString(key)
            : _supporterProduct is { } product
                ? string.Format(resources.GetString("SupporterPurchasePrice"), product.Price.FormattedPrice)
                : string.Empty;
        SupporterStatus.Visibility = string.IsNullOrEmpty(SupporterStatus.Text)
            ? Visibility.Collapsed : Visibility.Visible;
    }
}