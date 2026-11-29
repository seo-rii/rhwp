using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class PanelResizeThumb : ContentControl
{
    public PanelResizeThumb() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
}
