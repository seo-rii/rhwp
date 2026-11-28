using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async Task LoadTitleBarLogoAsync()
    {
        if (RhwpTitleLogo.Source is not null)
            return;

        try
        {
            using Stream? asset = typeof(DocumentEditor).Assembly.GetManifestResourceStream("Rhwp.WinUI.TitleLogo.png");
            if (asset is null)
                return;

            using var stream = asset.AsRandomAccessStream();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            RhwpTitleLogo.Source = bitmap;
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }
}
