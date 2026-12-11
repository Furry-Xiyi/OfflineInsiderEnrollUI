using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.ApplicationModel.Resources;

namespace OfflineInsiderEnrollUI.Dialogs
{
    public sealed partial class ErrorDialog : ContentDialog
    {
        public ErrorDialog(string message)
        {
            InitializeComponent();

            var loader = new ResourceLoader();
            string template = loader.GetString("ErrorDialog_Content");
            ErrorDialog_Content.Text = string.Format(template, message);
        }
    }
}