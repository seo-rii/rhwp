using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Rhwp.WinUI;

// The producer thread owns every interface except the completed swap chain.
// Each chain is presented exactly once and handed to the UI for composition.
internal sealed class D3dTileDevice : IDisposable
{
    // Slots are also strong roots. A timeout must never let the GC release
    // resources still referenced by a command list or a pending fence event.
    private static readonly D3dTileDevice?[] Slots = new D3dTileDevice?[2];
    private readonly Thread owner = Thread.CurrentThread;
    private readonly int slot;
    private readonly IDXGIFactory2 factory;
    private readonly ID3D12Device device;
    private readonly ID3D12CommandQueue queue;
    private readonly ID3D12Fence fence;
    private readonly AutoResetEvent completed;
    private readonly ulong presenter;
    private ulong sequence;
    private Frame? pending;
    private bool failed;
    private bool disposed;

    internal D3dTileDevice(ulong generation)
    {
        ArgumentOutOfRangeException.ThrowIfZero(generation);
        lock (Slots)
        {
            slot = Array.IndexOf(Slots, null);
            if (slot < 0) throw new InvalidOperationException("D3D tile producer limit reached.");
            Slots[slot] = this;
        }

        try
        {
            factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
            factory.EnumAdapters1(0, out var adapter).CheckError();
            using (adapter)
            {
                if ((adapter.Description1.Flags & AdapterFlags.Software) != 0)
                    throw new NotSupportedException("D3D tile presentation requires a hardware adapter.");
                device = D3D12.D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0);
                queue = device.CreateCommandQueue(CommandListType.Direct);
                fence = device.CreateFence();
                completed = new AutoResetEvent(false);
                presenter = D3dTileNative.Create(adapter.NativePointer, device.NativePointer, queue.NativePointer, generation);
            }
        }
        catch
        {
            ReleaseDevice();
            throw;
        }
    }

    internal IDXGISwapChain3 Render(D3dTileSnapshot snapshot, int width, int height,
        double scale, double originX, double originY)
    {
        CheckOwner();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (failed) throw new InvalidOperationException("D3D tile producer is no longer usable.");
        const int edge = PageTile.Size + 2 * PageTile.SamplingBorder;
        if (width is <= 0 or > edge || height is <= 0 or > edge ||
            !double.IsFinite(scale) || (float)scale <= 0 || scale > 16 ||
            !double.IsFinite(originX) || !double.IsFinite(originY) ||
            Math.Abs(originX) > 16_777_216 || Math.Abs(originY) > 16_777_216)
            throw new ArgumentException("Invalid D3D tile geometry.");

        var frame = new Frame();
        try
        {
            device.DeviceRemovedReason.CheckError();
            const Format bgra = Format.B8G8R8A8_UNorm;
            var texture = ResourceDescription.Texture2D(bgra, (uint)width, (uint)height,
                mipLevels: 1, flags: ResourceFlags.AllowRenderTarget | ResourceFlags.AllowSimultaneousAccess);
            frame.Source = device.CreateCommittedResource(HeapType.Default, HeapFlags.Shared, texture, ResourceStates.Common);
            var desc = new SwapChainDescription1
            {
                Width = (uint)width, Height = (uint)height, Format = bgra,
                SampleDescription = new SampleDescription(1, 0), BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput, Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Premultiplied,
            };
            using (var chain = factory.CreateSwapChainForComposition(queue, desc))
                frame.Chain = chain.QueryInterface<IDXGISwapChain3>();
            frame.Buffer = frame.Chain.GetBuffer<ID3D12Resource>(frame.Chain.CurrentBackBufferIndex);
            frame.Allocator = device.CreateCommandAllocator(CommandListType.Direct);
            frame.Commands = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, frame.Allocator);

            // The back buffer does not satisfy the native shared heap contract.
            // The producer proves COMMON decay and its own GPU completion.
            pending = frame;
            D3dTileNative.Render(presenter, frame.Source.NativePointer, snapshot, width, height, scale, originX, originY);
            pending = null;

            frame.Commands.ResourceBarrierTransition(frame.Source, ResourceStates.Common, ResourceStates.CopySource);
            frame.Commands.ResourceBarrierTransition(frame.Buffer, ResourceStates.Present, ResourceStates.CopyDest);
            frame.Commands.CopyResource(frame.Buffer, frame.Source);
            frame.Commands.ResourceBarrierTransition(frame.Buffer, ResourceStates.CopyDest, ResourceStates.Present);
            frame.Commands.Close();

            // Keep both textures, the command allocator and the event until
            // the copy has retired, including when Present reports failure.
            if (sequence >= ulong.MaxValue - 1) throw new InvalidOperationException("D3D fence exhausted.");
            ulong value = ++sequence;
            pending = frame;
            queue.ExecuteCommandList(frame.Commands);
            var result = frame.Chain.Present(0, PresentFlags.DoNotWait);
            queue.Signal(fence, value).CheckError();
            fence.SetEventOnCompletion(value, completed).CheckError();
            if (!completed.WaitOne(2000)) throw new TimeoutException("D3D tile copy did not complete.");
            // A removed device signals all events and returns UINT64_MAX.
            if (fence.CompletedValue != value) throw new InvalidOperationException("D3D copy fence mismatch.");
            device.DeviceRemovedReason.CheckError();
            pending = null;
            result.CheckError();
            if (result.Code != 0) throw new InvalidOperationException("DXGI did not present the tile.");

            var published = frame.Chain;
            frame.Chain = null;
            return published;
        }
        catch (D3dTileStaleException)
        {
            // Native explicitly certified that this unpublished texture can
            // be discarded. No copy or Present has been submitted yet.
            pending = null;
            throw;
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            if (pending is null) frame.Dispose();
        }
    }

    private void CheckOwner()
    {
        if (Thread.CurrentThread != owner)
            throw new InvalidOperationException("D3D tile producer called on a foreign thread.");
    }

    public void Dispose()
    {
        CheckOwner();
        if (disposed) return;
        disposed = true;
        D3dTileNative.Release(presenter, abandon: failed);
        // An unconfirmed submission keeps its slot through process exit.
        if (pending is null) ReleaseDevice();
    }

    private void ReleaseDevice()
    {
        completed?.Dispose();
        fence?.Dispose();
        queue?.Dispose();
        device?.Dispose();
        factory?.Dispose();
        lock (Slots) Slots[slot] = null;
    }

    private sealed class Frame : IDisposable
    {
        internal ID3D12Resource? Source;
        internal IDXGISwapChain3? Chain;
        internal ID3D12Resource? Buffer;
        internal ID3D12CommandAllocator? Allocator;
        internal ID3D12GraphicsCommandList? Commands;

        public void Dispose()
        {
            Commands?.Dispose();
            Allocator?.Dispose();
            Buffer?.Dispose();
            Chain?.Dispose();
            Source?.Dispose();
        }
    }
}
