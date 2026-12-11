using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Diagnostics;
using Windows.ApplicationModel;
using Windows.Storage;

namespace OfflineInsiderEnrollUI.Pages
{
    public sealed partial class SettingsPage : Page
    {
        private ApplicationDataContainer localSettings = ApplicationData.Current.LocalSettings;
        private bool _isInitializing = true;

        public SettingsPage()
        {
            this.InitializeComponent();
            this.Loaded += SettingsPage_Loaded;
        }

        private void SettingsScroll_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (SettingsContentHost is null || SettingsContent is null) return;

            var margin = SettingsContentHost.Margin;
            var available = Math.Max(0, e.NewSize.Width - margin.Left - margin.Right);
            SettingsContent.Width = Math.Min(SettingsContent.MaxWidth, available);
        }

        private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
        {
            _isInitializing = true;
            LoadUI();
            LoadAppInfo();
            _isInitializing = false;
        }

        private void LoadUI()
        {
            string theme = localSettings.Values["AppTheme"] as string ?? localSettings.Values["Theme"] as string ?? "System";
            RbTheme.SelectedIndex = theme switch
            {
                "Light" => 1,
                "Dark" => 2,
                _ => 0
            };

            string material = localSettings.Values["AppMaterial"] as string ?? localSettings.Values["Material"] as string ?? "MicaAlt";
            RbMaterial.SelectedIndex = material switch
            {
                "MicaAlt" => 1,
                "Acrylic" => 2,
                _ => 0
            };

            SoundToggle.IsOn = localSettings.Values["EnableSound"] is true;
        }

        public void LoadAppInfo()
        {
            try
            {
                TxtAppName.Text = Package.Current.DisplayName;
                var v = Package.Current.Id.Version;
                TxtVersion.Text = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
                ImgAppIcon.Source = new BitmapImage(Package.Current.Logo);
                var strings = new Microsoft.Windows.ApplicationModel.Resources.ResourceLoader();
                TxtCopyright.Text = $"© {DateTime.Now.Year} {Package.Current.PublisherDisplayName}. {strings.GetString("Copyright_AllRightsReserved")}";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LoadAppInfo 错误: {ex.Message}");
            }
        }

        private void AboutLibrariesHeader_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBlock title) return;
            for (DependencyObject? parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(title);
                 parent is not null; parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
            {
                if (parent is CommunityToolkit.WinUI.Controls.SettingsCard card && ReferenceEquals(card.Header, title))
                {
                    card.MinHeight = 44;
                    card.Padding = new Thickness(16, 8, 4, 8);
                    return;
                }
                if (parent is CommunityToolkit.WinUI.Controls.SettingsExpander) return;
            }
        }


        private void OpenExternalLink(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance.OpenExternalLink(sender, e);
        }

        private void RbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;

            string value = RbTheme.SelectedIndex switch
            {
                1 => "Light",
                2 => "Dark",
                _ => "System"
            };
            var theme = RbTheme.SelectedIndex switch
            {
                1 => ElementTheme.Light,
                2 => ElementTheme.Dark,
                _ => ElementTheme.Default
            };

            localSettings.Values["AppTheme"] = value;
            AppThemeManager.CurrentTheme = theme;

            if (App.MainWindow?.Content is FrameworkElement root)
                root.RequestedTheme = theme;

            AppThemeManager.UpdateTitleBarColors();
        }

        private void RbMaterial_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;

            string value = RbMaterial.SelectedIndex switch
            {
                1 => "MicaAlt",
                2 => "Acrylic",
                _ => "Mica"
            };

            localSettings.Values["AppMaterial"] = value;
            AppThemeManager.CurrentMaterial = value switch
            {
                "MicaAlt" => BackgroundMaterial.MicaAlt,
                "Acrylic" => BackgroundMaterial.Acrylic,
                _ => BackgroundMaterial.Mica
            };

            AppThemeManager.ApplyMaterial();
        }

        private void SoundToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;

            bool isOn = SoundToggle.IsOn;
            localSettings.Values["EnableSound"] = isOn;

            ElementSoundPlayer.State = isOn
                ? ElementSoundPlayerState.On
                : ElementSoundPlayerState.Off;
        }
    }
}