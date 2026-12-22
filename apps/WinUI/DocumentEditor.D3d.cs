using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    // Count reserved, live and zoom-fallback panels across all tabs. Each
    // has two BGRA buffers of at most (512 + 4)² pixels.
    private const int MaxTilePanels = 4;
    private static int tilePanels;
    private D3dTileProducer? tileProducer;
    private Task tileShutdown = Task.CompletedTask;
    private ulong tileViewGeneration;
    private bool? d3dAvailable;

    [ComImport, Guid("63aad0b8-7c24-40ff-85a8-640d944cc325"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        void SetSwapChain(nint chain);
    }

    private static void DetachPanel(SwapChainPanel panel)
    {
        try
        {
            panel.As<ISwapChainPanelNative>().SetSwapChain(0);
            Interlocked.Decrement(ref tilePanels);
        }
        catch (Exception error)
        {
            // Never reuse an unconfirmed slot.
            Debug.WriteLine(error);
        }
    }

    private void StopTileProducer(bool repaint)
    {
        if (tileProducer is null) return;
        tileShutdown = tileProducer.Stop();
        tileProducer = null;
        foreach (var surface in pageSurfaces.Values) surface.ClearPanels();
        tilePlan = null;
        if (repaint) QueueRender();
    }

    private async Task<bool> TryPaintD3dTileAsync(PageInfo measured, PageViewport viewport, double deviceScale,
        CancellationToken token, Func<bool> stillVisible, Action<SwapChainPanel> publish)
    {
        if (!editorWindowActive || memoryConstrained || !tileShutdown.IsCompleted || viewport.Scale > 16 ||
            !(d3dAvailable ??= Environment.GetEnvironmentVariable("RHWP_WINUI_D3D_TILES") == "1" &&
                D3dTileNative.Available()))
            return false;

        if (Interlocked.Increment(ref tilePanels) > MaxTilePanels)
        {
            Interlocked.Decrement(ref tilePanels);
            return false;
        }

        SwapChainPanel? panel = null;
        bool published = false;
        try
        {
            var owner = tileProducer ??= new D3dTileProducer();
            bool Current() => ReferenceEquals(owner, tileProducer) && !token.IsCancellationRequested &&
                editorWindowActive && !memoryConstrained && suspendedView is null && stillVisible();
            using var snapshot = await worker.CaptureTileAsync(measured, checked(++tileViewGeneration),
                owner.Generation, deviceScale, token);
            if (!Current()) return false;
            using var chain = await owner.Submit(snapshot, viewport, token);
            if (chain is null || !Current() || !D3dTileNative.IsCurrent(snapshot)) return false;

            // SetSwapChain retains its own reference. Attach and detach on the
            // XAML thread, including the exception path before publication.
            panel = new SwapChainPanel { IsHitTestVisible = false, UseLayoutRounding = false };
            panel.As<ISwapChainPanelNative>().SetSwapChain(chain.NativePointer);
            publish(panel);
            published = true;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            d3dAvailable = false;
            StopTileProducer(repaint: true);
            return false;
        }
        finally
        {
            if (!published)
            {
                if (panel is null) Interlocked.Decrement(ref tilePanels);
                else DetachPanel(panel);
            }
        }
    }
}
