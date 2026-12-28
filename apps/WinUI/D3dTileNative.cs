using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record D3dTileStamp(ulong DocumentId, ulong Revision, ulong FontGeneration,
    ulong ViewGeneration, ulong DeviceGeneration, double DeviceScale)
{
    internal bool Matches(JsonElement stamp) =>
        stamp.GetProperty("documentId").GetUInt64() == DocumentId &&
        stamp.GetProperty("revision").GetUInt64() == Revision &&
        stamp.GetProperty("fontGeneration").GetUInt64() == FontGeneration &&
        stamp.GetProperty("viewGeneration").GetUInt64() == ViewGeneration &&
        stamp.GetProperty("deviceGeneration").GetUInt64() == DeviceGeneration &&
        stamp.GetProperty("deviceScale").GetDouble() == DeviceScale;
}

// Only immutable presentation snapshots can cross from the worker to the GPU
// thread. Keep the registration alive throughout a render or frame check.
internal sealed class D3dTileSnapshot : SafeHandle
{
    internal D3dTileSnapshot(ulong id, D3dTileStamp stamp, uint page) : base(IntPtr.Zero, ownsHandle: true)
    {
        Stamp = stamp;
        Page = page;
        SetHandle(unchecked((IntPtr)(long)id));
    }

    internal D3dTileStamp Stamp { get; }
    internal DocumentTarget Target => new(Stamp.DocumentId, Stamp.Revision);
    internal uint Page { get; }
    internal ulong FontGeneration => Stamp.FontGeneration;
    internal ulong ViewGeneration => Stamp.ViewGeneration;
    internal ulong DeviceGeneration => Stamp.DeviceGeneration;
    internal double DeviceScale => Stamp.DeviceScale;
    public override bool IsInvalid => handle == IntPtr.Zero;

    internal T Use<T>(Func<ulong, T> action)
    {
        bool held = false;
        try
        {
            DangerousAddRef(ref held);
            return action(unchecked((ulong)handle.ToInt64()));
        }
        finally { if (held) DangerousRelease(); }
    }

    protected override bool ReleaseHandle()
    {
        try
        {
            D3dTileNative.Presentation(new { op = "snapshotRelease", snapshot = unchecked((ulong)handle.ToInt64()) });
            return true;
        }
        catch (Exception error) { Debug.WriteLine(error); return false; }
    }
}

// Only an explicit native discard receipt lets the device retire this
// unpublished target without quarantining an uncertain GPU submission.
internal sealed class D3dTileStaleException() : InvalidOperationException("Stale unpublished D3D tile.");

internal static class D3dTileNative
{
    private const string Library = "rhwp_native_ffi";
    private const string Backend = "d3d12Ganesh";
    private const string PixelFormat = "bgra8UnormPremultiplied";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rhwp_d3d_capabilities();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rhwp_d3d_presenter_create(IntPtr adapter, IntPtr device, IntPtr queue,
        ulong generation, byte[] config, UIntPtr length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rhwp_d3d_presenter_render(ulong presenter, IntPtr resource, byte[] request, UIntPtr length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rhwp_d3d_presenter_request(ulong presenter, byte[] request, UIntPtr length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rhwp_d3d_frame_check(byte[] request, UIntPtr length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rhwp_presentation_request(byte[] request, UIntPtr length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void rhwp_string_free(IntPtr value);

    private static JsonElement ReadReply(IntPtr pointer, bool rendering = false)
    {
        if (pointer == IntPtr.Zero) throw new InvalidDataException("Missing D3D reply.");
        try
        {
            using var json = JsonDocument.Parse(Marshal.PtrToStringUTF8(pointer)
                ?? throw new InvalidDataException("Invalid D3D reply."));
            var reply = json.RootElement;
            RequireSuccess(reply, rendering);
            return reply.Clone();
        }
        finally { rhwp_string_free(pointer); }
    }

    internal static void RequireSuccess(JsonElement reply, bool rendering)
    {
        if (reply.GetProperty("ok").GetBoolean()) return;
        string? code = reply.GetProperty("code").GetString();
        if (rendering && code == "staleFrame" &&
            reply.TryGetProperty("retryable", out var retryable) && retryable.ValueKind == JsonValueKind.True &&
            reply.TryGetProperty("unpublishedTargetSafeToDiscard", out var safe) && safe.ValueKind == JsonValueKind.True)
            throw new D3dTileStaleException();
        throw new NativeRequestException(code, reply.GetProperty("error").GetString());
    }

    internal static JsonElement Presentation(object command)
    {
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(command, Wire);
        return ReadReply(rhwp_presentation_request(request, (UIntPtr)request.Length));
    }

    internal static bool Available()
    {
        try
        {
            var caps = ReadReply(rhwp_d3d_capabilities());
            if (!caps.GetProperty("available").GetBoolean()) return false;
            using var session = JsonDocument.Parse(Rhwp.RhwpNative.SessionCapabilities());
            var presentation = session.RootElement.GetProperty("presentation");
            return session.RootElement.GetProperty("ok").GetBoolean() &&
                session.RootElement.GetProperty("abiVersion").GetInt32() == 1 &&
                caps.GetProperty("abiVersion").GetInt32() == 1 &&
                caps.GetProperty("typedPointers").GetBoolean() && caps.GetProperty("ownerThreadHandles").GetBoolean() &&
                caps.GetProperty("producerApi").GetString() == Backend &&
                caps.GetProperty("producerGpuCompletion").GetString() == "checkedQueueFence" &&
                !caps.GetProperty("consumerGpuCompletion").GetBoolean() &&
                caps.GetProperty("wholeFrameReadbacks").GetUInt64() == 0 &&
                caps.GetProperty("pixelFormat").GetString() == PixelFormat &&
                caps.GetProperty("colorSpace").GetString() == "srgb" && caps.GetProperty("origin").GetString() == "topLeft" &&
                presentation.GetProperty("abiVersion").GetInt32() == 1 &&
                presentation.GetProperty("workerRenderSnapshots").GetBoolean() &&
                presentation.GetProperty("crossThreadHandles").GetBoolean() &&
                presentation.GetProperty("fullStampChecks").GetBoolean();
        }
        catch (Exception error) { Debug.WriteLine(error); return false; }
    }

    // Presenter creation, rendering and release must share the same producer OS thread.
    internal static ulong Create(IntPtr adapter, IntPtr device, IntPtr queue, ulong generation)
    {
        if (adapter == IntPtr.Zero || device == IntPtr.Zero || queue == IntPtr.Zero || generation == 0)
            throw new ArgumentException("A live D3D12 adapter, device, queue and device generation are required.");
        byte[] config = "{}"u8.ToArray();
        var reply = ReadReply(rhwp_d3d_presenter_create(adapter, device, queue, generation, config, (UIntPtr)config.Length));
        ulong presenter = reply.GetProperty("presenter").GetUInt64();
        if (presenter == 0) throw new InvalidDataException("Missing D3D presenter.");
        try
        {
            var info = reply.GetProperty("info");
            if (info.GetProperty("backend").GetString() != Backend || info.GetProperty("state").GetString() != "active" ||
                info.GetProperty("deviceGeneration").GetUInt64() != generation)
                throw new InvalidDataException("Unexpected D3D presenter identity.");
            return presenter;
        }
        catch
        {
            Release(presenter, abandon: true);
            throw;
        }
    }

    internal static void Render(ulong presenter, IntPtr resource, D3dTileSnapshot snapshot,
        int width, int height, double scale, double originX, double originY)
    {
        if (presenter == 0 || resource == IntPtr.Zero || width is <= 0 or > 4096 || height is <= 0 or > 4096 ||
            width * height > 4 * 1024 * 1024 || !double.IsFinite(scale) || scale is <= 0 or > 16 ||
            !double.IsFinite(originX) || !double.IsFinite(originY))
            throw new ArgumentException("Invalid D3D tile request.");

        snapshot.Use(id =>
        {
            byte[] request = RenderRequest(snapshot.Stamp, id, width, height, scale, originX, originY);
            var reply = ReadReply(rhwp_d3d_presenter_render(presenter, resource, request, (UIntPtr)request.Length),
                rendering: true);
            CheckFrame(reply.GetProperty("frame"), snapshot.Stamp, width, height);
            return true;
        });
    }

    internal static byte[] RenderRequest(D3dTileStamp stamp, ulong id, int width, int height,
        double scale, double originX, double originY) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            stamp,
            target = new { width, height, stamp.DeviceGeneration },
            placements = new[] { new { snapshot = id, scale, originX, originY, backgroundColor = uint.MaxValue } },
            clearColor = uint.MaxValue,
        }, Wire);

    internal static void CheckFrame(JsonElement frame, D3dTileStamp stamp, int width, int height)
    {
        var target = frame.GetProperty("target");
        if (frame.GetProperty("backend").GetString() != Backend || !stamp.Matches(frame.GetProperty("stamp")) ||
            target.GetProperty("deviceGeneration").GetUInt64() != stamp.DeviceGeneration ||
            target.GetProperty("width").GetInt32() != width || target.GetProperty("height").GetInt32() != height ||
            frame.GetProperty("pageCount").GetInt32() != 1 || frame.GetProperty("submission").GetUInt64() == 0 ||
            frame.GetProperty("pixelFormat").GetString() != PixelFormat || frame.GetProperty("colorSpace").GetString() != "srgb" ||
            frame.GetProperty("alpha").GetString() != "premultiplied" || frame.GetProperty("origin").GetString() != "topLeft" ||
            !frame.GetProperty("producerGpuComplete").GetBoolean() || !frame.GetProperty("resourceCommon").GetBoolean() ||
            frame.GetProperty("producerFenceValue").GetUInt64() is 0 or ulong.MaxValue ||
            frame.GetProperty("consumerGpuComplete").GetBoolean() ||
            frame.GetProperty("wholeFrameReadbacks").GetUInt64() != 0)
            throw new InvalidDataException("Missing or inconsistent D3D tile completion proof.");
    }

    internal static bool IsCurrent(D3dTileSnapshot snapshot)
    {
        try
        {
            return snapshot.Use(id =>
            {
                byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { snapshot.Stamp, snapshots = new[] { id } }, Wire);
                return ReadReply(rhwp_d3d_frame_check(request, (UIntPtr)request.Length)).GetProperty("current").GetBoolean();
            });
        }
        catch (Exception error) { Debug.WriteLine(error); return false; }
    }

    internal static void Release(ulong presenter, bool abandon)
    {
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { op = abandon ? "abandon" : "release" });
        ReadReply(rhwp_d3d_presenter_request(presenter, request, (UIntPtr)request.Length));
    }
}
