using System.Drawing;

namespace Rhwp.WinUI;

internal static class WorkspaceWindowPlacement
{
    internal static Rectangle? FitToDisplay(Rectangle saved, Rectangle display, Rectangle workArea)
    {
        // AppWindow.Position and DisplayArea.OuterBounds are in virtual-screen pixels.
        // WorkArea is relative to the display, including any taskbar inset.
        if (workArea.X < 0 || workArea.Y < 0 || workArea.Width <= 0 || workArea.Height <= 0 ||
            (long)workArea.X + workArea.Width > display.Width || (long)workArea.Y + workArea.Height > display.Height)
            return null;

        long left = (long)display.X + workArea.X;
        long top = (long)display.Y + workArea.Y;
        long right = left + workArea.Width;
        long bottom = top + workArea.Height;
        if (right > int.MaxValue || bottom > int.MaxValue) return null;

        int width = Math.Clamp(saved.Width, Math.Min(480, workArea.Width), workArea.Width);
        int height = Math.Clamp(saved.Height, Math.Min(320, workArea.Height), workArea.Height);
        return new((int)Math.Clamp((long)saved.X, left, right - width),
            (int)Math.Clamp((long)saved.Y, top, bottom - height), width, height);
    }
}
