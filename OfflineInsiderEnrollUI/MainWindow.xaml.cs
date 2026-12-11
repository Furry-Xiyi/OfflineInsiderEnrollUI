using Microsoft.UI.Windowing;
using Windows.Graphics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.ApplicationModel.Resources;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.System;
using OfflineInsiderEnrollUI.Dialogs;
using OfflineInsiderEnrollUI.Pages;

namespace OfflineInsiderEnrollUI
{
    public sealed partial class MainWindow : Window
    {
        public static MainWindow Instance { get; private set; } = null!;
        public ObservableCollection<string> BreadcrumbItems { get; } = new ObservableCollection<string>();
        private readonly ResourceLoader _loader = new ResourceLoader();
        private bool _windowCheckQueued;

        public async void OpenExternalLink(object sender, RoutedEventArgs e)
        {
            var root = (ContentFrame.Content as FrameworkElement)?.XamlRoot;
            if (root == null)
                return;

            if (sender is Button btn && btn.Tag is string url)
            {
                var dialog = new ExternalOpenDialog { XamlRoot = root };
                var result = await dialog.ShowAsync();

                if (result == ContentDialogResult.Primary)
                    await Launcher.LaunchUriAsync(new Uri(url));
            }
            else if (sender is HyperlinkButton link && link.Tag is string linkUrl)
            {
                var dialog = new ExternalOpenDialog { XamlRoot = root };
                var result = await dialog.ShowAsync();

                if (result == ContentDialogResult.Primary)
                    await Launcher.LaunchUriAsync(new Uri(linkUrl));
            }
        }

        public MainWindow()
        {
            this.InitializeComponent();
            BreadcrumbNav.ItemsSource = BreadcrumbItems;
            Instance = this;

            if (Content is FrameworkElement root)
                root.RequestedTheme = AppThemeManager.CurrentTheme;

            TitleBarArea.Window = this;

            // 移除原本在这里的 NavigateByTag("home")，让给 StartLoadingContent 以保证 Splash 优先渲染
            ContentFrame.Navigated += ContentFrame_Navigated;

            if (Content is FrameworkElement rootEl)
                rootEl.Loaded += Root_Loaded;

        }

        // 专门提取出来的加载逻辑
        public void StartLoadingContent()
        {
            NavView.SelectedItem = NavView.MenuItems[0];
            NavigateByTag("home");
        }

        private static Type? TagToPageType(string? tag) =>
            tag == "home" ? typeof(HomePage) : null;

        private void NavigateByTag(string? tag)
        {
            var pageType = TagToPageType(tag);
            if (pageType != null && ContentFrame.CurrentSourcePageType != pageType)
                ContentFrame.Navigate(pageType);
        }

        private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            if (args.IsSettingsInvoked)
            {
                if (ContentFrame.CurrentSourcePageType != typeof(SettingsPage))
                    ContentFrame.Navigate(typeof(SettingsPage));
                return;
            }

            string? tag = args.InvokedItemContainer?.Tag?.ToString();
            NavigateByTag(tag);
        }

        private void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
        {
            if (ContentFrame.CanGoBack) ContentFrame.GoBack();
        }

        private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
        {
            UpdateBackButton();
            UpdateSelectedNavItem(e.SourcePageType);
            UpdateBreadcrumb(e.SourcePageType);
        }

        private void UpdateBackButton() =>
            NavView.IsBackEnabled = ContentFrame.CanGoBack;

        private void UpdateSelectedNavItem(Type pageType)
        {
            if (pageType == typeof(SettingsPage))
            {
                NavView.SelectedItem = NavView.SettingsItem;
                return;
            }

            string? pageName = pageType?.Name;
            if (pageName == null) return;

            foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            {
                string? tag = item.Tag?.ToString();
                if (TagToPageType(tag) == pageType)
                {
                    NavView.SelectedItem = item;
                    return;
                }
            }
        }

        private void UpdateBreadcrumb(Type pageType)
        {
            string? resourceKey = pageType == typeof(HomePage) ? "Home_Breadcrumb"
                : pageType == typeof(SettingsPage) ? "Settings_Breadcrumb"
                : null;
            BreadcrumbItems.Clear();
            if (resourceKey is not null)
                BreadcrumbItems.Add(_loader.GetString(resourceKey));

            BreadcrumbPanel.Visibility = resourceKey is null ? Visibility.Collapsed : Visibility.Visible;
        }

        // 接收已加载完成的信号
        public async Task FinishLoadingAndHideSplashAsync()
        {
            // 收到信息后延迟 500ms
            await Task.Delay(500);

            SplashFadeOut.Completed += (s, e) =>
            {
                SplashOverlay.Visibility = Visibility.Collapsed;
            };

            SplashFadeOut.Begin();
        }

        private void QueueWindowSizeCheck()
        {
            if (_windowCheckQueued) return;
            _windowCheckQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _windowCheckQueued = false;
                if (Content is not FrameworkElement { XamlRoot: { } root } ||
                    AppWindow.Presenter is not OverlappedPresenter presenter) return;

                double scale = root.RasterizationScale;
                var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;
                int width = Math.Min((int)Math.Ceiling(800 * scale), area?.Width ?? int.MaxValue);
                int height = Math.Min((int)Math.Ceiling(520 * scale), area?.Height ?? int.MaxValue);
                if (width <= 0 || height <= 0) return;
                try
                {
                    if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
                    if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or NotSupportedException)
                {
                    System.Diagnostics.Debug.WriteLine(error.Message);
                }

                // The public AppWindow API also handles runtimes that ignore the preferred
                // minimum during tracking. No window subclass or native message hook is needed.
                var size = AppWindow.Size;
                if (presenter.State == OverlappedPresenterState.Restored &&
                    (size.Width < width || size.Height < height))
                    AppWindow.Resize(new SizeInt32(Math.Max(size.Width, width), Math.Max(size.Height, height)));
            });
        }

        private void Root_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { XamlRoot: { } xamlRoot })
            {
                QueueWindowSizeCheck();
                xamlRoot.Changed += (_, _) => QueueWindowSizeCheck();
                AppWindow.Changed += (_, args) =>
                {
                    if (args.DidSizeChange || args.DidPresenterChange) QueueWindowSizeCheck();
                };
            }
            TitleBarArea.Title = Package.Current.DisplayName;
            ImgAppIcon.Source = new BitmapImage(Package.Current.Logo);

            UpdateBackButton();

            if (Content is FrameworkElement root)
            {
                root.ActualThemeChanged -= AppThemeManager.OnActualThemeChanged;
                root.ActualThemeChanged += AppThemeManager.OnActualThemeChanged;
            }
        }

    }
}