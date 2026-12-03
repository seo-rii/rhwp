using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private bool restoreAfterTransferFailure;

    private void OnTabTearOutWindowRequested(TabView sender, TabViewTabTearOutWindowRequestedEventArgs args)
    {
        args.NewWindowId = app.CreateTabMoveWindow(args.Tabs.FirstOrDefault() as TabViewItem).AppWindow.Id;
    }

    private void OnTabTearOutRequested(TabView sender, TabViewTabTearOutRequestedEventArgs args)
    {
        // The same native move can merge a tab and then tear it out again.
        // Keep using the window that WinUI is already moving.
        if (args.Tabs.FirstOrDefault() is TabViewItem tab && app.TabMoveWindow is { } destination)
        {
            MoveTabTo(destination, tab, index: 0);
            if (destination.OwnsSoleTornOutTab(tab))
                app.TrackTornOutTab(destination, tab);
        }
    }

    private void OnExternalTornOutTabsDropping(TabView sender, TabViewExternalTornOutTabsDroppingEventArgs args)
    {
        args.AllowDrop = CanAcceptTransfer && args.Tabs.FirstOrDefault() is TabViewItem tab &&
            tab.Tag is DocumentEditor { WindowOwner: { } source } && source != this && source.CanTransfer(tab);
    }

    private void OnExternalTornOutTabsDropped(TabView sender, TabViewExternalTornOutTabsDroppedEventArgs args)
    {
        if (args.Tabs.FirstOrDefault() is TabViewItem tab && tab.Tag is DocumentEditor { WindowOwner: { } source })
        {
            app.NativeTabDropReceived(tab);
            source.MoveTabTo(this, tab, args.DropIndex);
        }
    }

    internal nint TabWindowHandle => windowClosed ? 0 : Win32Interop.GetWindowFromWindowId(AppWindow.Id);

    internal bool OwnsSoleTornOutTab(TabViewItem item) => createdForTabTearOut && !windowClosed &&
        tabs.TabItems.Count == 1 && tabs.TabItems[0] == item && CanTransfer(item);

    internal void AcceptReleasedTab(MainWindow preview, TabViewItem item, PointInt32 pointer)
    {
        if (!CanAcceptTransfer || !tabs.CanTearOutTabs || tabs.Visibility != Visibility.Visible ||
            !AppWindow.IsVisible || tabs.XamlRoot is not { } root)
            return;

        var point = root.CoordinateConverter.ConvertScreenToLocal(pointer);
        DependencyObject? hitElement = VisualTreeHelper.FindElementsInHostCoordinates(point, root.Content).FirstOrDefault();
        while (hitElement is not null && hitElement is not TabViewItem && hitElement != tabs)
            hitElement = VisualTreeHelper.GetParent(hitElement);
        var hit = hitElement as TabViewItem;
        int index = hit is null ? -1 : tabs.TabItems.IndexOf(hit);
        if (hit is null || index < 0)
            return;
        var inTab = root.Content.TransformToVisual(hit).TransformPoint(point);
        preview.MoveTabTo(this, item, inTab.X < hit.ActualWidth / 2 ? index : index + 1);
        if (item.Tag is DocumentEditor editor && editor.WindowOwner == this)
            Activate();
    }

    private bool CanAcceptTransfer => !managingDocuments && !closingWindow &&
        ActiveEditor is not { CanTransferView: false };

    private bool CanTransfer(TabViewItem tab) => !managingDocuments && !closingWindow && tabs.TabItems.Contains(tab) &&
        tab.Tag is DocumentEditor { CanTransferView: true };

    private void MoveTabTo(MainWindow destination, TabViewItem tab, int index)
    {
        if (destination == this || !tabs.TabItems.Contains(tab))
            return;

        // Both windows use the same dispatcher. Removing the presenters
        // releases their visual parents while the editor and worker stay alive.
        int sourceIndex = tabs.TabItems.IndexOf(tab);
        var editor = (DocumentEditor)tab.Tag;
        RemoveTab(tab);
        try
        {
            destination.InsertTab(tab, Math.Clamp(index, 0, destination.tabs.TabItems.Count));
            if (destination.createdForTabTearOut)
            {
                // The control shows the real torn-out window after this callback returns.
                // Keep the existing transfer rollback if DWM cannot reveal the attached editor.
                if (destination.reservedWindowCloaked)
                {
                    NativeTabDrop.RevealReservedWindow(destination.TabWindowHandle);
                    destination.reservedWindowCloaked = false;
                }
                destination.AppWindow.IsShownInSwitchers = true;
                // WinUI may have activated this HWND while it was still an empty host.
                if (NativeTabDrop.IsForeground(destination.TabWindowHandle))
                    app.RememberDocumentWindow(destination);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or ArgumentException)
        {
            // Preserve the live editor even if XAML rejects a cross-root attach.
            if (destination.tabs.TabItems.Contains(tab))
                destination.RemoveTab(tab);
            else if (editor.WindowOwner == destination)
                editor.DetachFromWindow();
            InsertTab(tab, sourceIndex);
            restoreAfterTransferFailure = tabs.TabItems.Count == 1;
            editor.ReportTabTransferFailure();
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    internal void UpdateTabDragAvailability()
    {
        if (windowClosed)
            return;

        bool ready = tabs.Visibility == Visibility.Visible && tabs.TabItems.Count != 0 &&
            !managingDocuments && !closingWindow && tabs.TabItems.OfType<TabViewItem>().All(CanTransfer);
        // WinUI discovers drop targets through CanTearOutTabs. A reserved tear-out window
        // can outlive the pointer gesture, including while a new editor window opens.
        // Keep the source registered during the native move, and register ready targets immediately.
        if (ready || app.TabMoveWindow is null)
            tabs.CanTearOutTabs = ready;
    }
}
