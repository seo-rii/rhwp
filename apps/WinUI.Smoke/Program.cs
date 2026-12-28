using System.Security.Cryptography;
using Rhwp.WinUI;

if (args is ["--search-contract-only", var searchForm])
{
    await SearchSmoke.RunAsync(searchForm);
    return;
}

if (args is ["--proofreading-contract-only"])
{
    await ProofreadingSmoke.RunAsync();
    return;
}

if (args is ["--proofreading-fixture", var proofreadingMode, var proofreadingArgument])
{
    await ProofreadingSmoke.RunFixtureAsync(proofreadingMode, proofreadingArgument);
    return;
}

if (args is ["--agent-layout-review"] or ["--agent-layout-review-native"])
{
    await LocalAgentSmoke.CheckLayoutReviewPolicyAsync();
    if (args[0].EndsWith("-native", StringComparison.Ordinal))
        await LocalAgentSmoke.CheckNativeLayoutReviewAsync();
    return;
}

if (args is ["--local-agent-formatting-contract-only"] or ["--local-agent-formatting-contract-only", _])
{
    await LocalAgentFormattingSmoke.RunAsync(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["--local-agent-objects-contract-only"] or ["--local-agent-objects-contract-only", _])
{
    await LocalAgentObjectSmoke.RunAsync(args.Length > 1 ? args[1] : null);
    return;
}

if (args is ["--local-agent-review-worker"] or ["--local-agent-review-worker", _])
{
    await LocalAgentBatchSmoke.RunWorkerAsync(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["--local-agent-batch-contract-only"])
{
    await LocalAgentBatchSmoke.RunAsync();
    return;
}

if (args is ["--local-agent-conversation-contract-only"])
{
    await LocalAgentConversationSmoke.RunAsync();
    return;
}

if (args is ["--explorer-preview-registration-contract-only"])
{
    ExplorerPreviewRegistrationSmoke.Run();
    return;
}

if (args is ["--pdf-open", ..])
{
    if (args.Length != 3)
        throw new ArgumentException("Pass --pdf-open followed by the table PDF and an HWPX path.");
    await PdfOpenSmoke.RunAsync(args[1], args[2]);
    return;
}

if (args is ["--status-progress-contract-only"])
{
    StatusProgressSmoke.Run();
    return;
}

if (args is ["--image-tile-seam-fixture", var imageFixture])
{
    await ResponsivePaintSmoke.WritePictureFixtureAsync(imageFixture);
    return;
}

if (args is ["--typing-paint-contract-only"])
{
    await ResponsivePaintSmoke.RunAsync();
    return;
}

// The interactive Windows probe copies this test host to a private PATH directory.
if (Environment.GetEnvironmentVariable("RHWP_GUI_AGENT_FIXTURE_APP") is { Length: > 0 } editorExe &&
    Path.GetFileNameWithoutExtension(Environment.ProcessPath) is "codex" or "claude")
{
    Console.InputEncoding = Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    var provider = args.Contains("app-server") ? LocalAgentProvider.Codex : LocalAgentProvider.Claude;
    await LocalAgentSmoke.RunPageProviderAsync(provider, args, editorExe);
    return;
}

if (args is ["--print-pixels-contract-only"])
{
    NativeWorkerDispatcher.CheckPrintPixels();
    return;
}

if (args is ["--document-backup-contract-only"])
{
    await DocumentBackupSmoke.RunAsync();
    return;
}

if (args is ["--status-navigation-contract-only"])
{
    await StatusNavigationSmoke.RunAsync();
    return;
}

if (args is ["--background-save-contract-only"])
{
    await BackgroundSaveSmoke.RunAsync();
    return;
}

if (args is ["--document-recovery-contract-only"])
{
    await RecoverySmoke.RunAsync();
    return;
}

if (args is ["--app-update-contract-only"])
{
    await AppUpdateSmoke.RunAsync();
    return;
}

if (args is ["--shortcut-settings-contract-only"])
{
    EditorShortcutSmoke.Run();
    return;
}

if (args is ["--workspace-contract-only"])
{
    await WorkspaceSmoke.RunAsync();
    return;
}

if (args is ["--memory-pressure-contract-only"])
{
    await MemoryPressureSmoke.RunAsync();
    return;
}

if (args is ["--d3d-tile-contract-only"])
{
    await D3dTileSmoke.RunAsync();
    return;
}

if (args is ["--selection-formatting-contract-only"])
{
    SelectionFormattingScheduleSmoke.Run();
    return;
}

if (args is ["--startup-capability-contract-only"])
{
    await StartupCapabilitySmoke.RunAsync();
    return;
}

if (args is ["--document-history-contract-only"])
{
    await DocumentHistorySmoke.RunAsync();
    return;
}

if (args is ["--launch-routing-contract-only"])
{
    await EditorLaunchSmoke.RunAsync();
    return;
}

if (args is ["--blank-tab-contract-only"])
{
    await EditorSmoke.CheckBlankTabContractAsync();
    return;
}

if (args is ["--equation-properties-contract"] or ["--equation-properties-contract", "--legacy"])
{
    await EquationPropertiesSmoke.RunAsync(expectSupport: args.Length == 1);
    return;
}

if (args is ["--drawing-interaction-contract-only"])
{
    DrawingInteractionSmoke.Run();
    return;
}

if (args is [LocalAgentMcpServer.Command, var sessionId])
{
    Environment.ExitCode = LocalAgentMcpServer.RunChild([Environment.ProcessPath!, LocalAgentMcpServer.Command, sessionId]);
    return;
}

if (args is ["--local-agent-picture-worker"] or ["--local-agent-picture-worker", _])
{
    await LocalAgentSmoke.CheckPictureToolAsync(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["--local-agent-table-worker"] or ["--local-agent-table-worker", _])
{
    await LocalAgentSmoke.CheckTableToolsAsync(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["--local-agent-page-worker", var fixture])
{
    await LocalAgentSmoke.CheckPageWorkerAsync(fixture);
    return;
}

if (args is ["--pinch-zoom-contract-only"])
{
    PinchZoomSmoke.Run();
    return;
}

if (args is ["--presentation-metrics-contract-only"])
{
    PresentationMetricsSmoke.Run();
    return;
}

if (args is ["--local-agent-contract-only"])
{
    await LocalAgentSmoke.RunAsync();
    return;
}

if (args is ["--local-agent-stub", .. var stubArguments])
{
    await LocalAgentSmoke.RunStubAsync(stubArguments);
    return;
}

if (args is ["--pdf-contract-only"])
{
    await LivePdfSmoke.RunAsync(expectExport: false);
    return;
}

if (args is ["--live-property-contract-only"])
{
    LivePropertySmoke.Run();
    return;
}

if (args is ["--reference-contract-only"])
{
    await ReferenceSmoke.RunAsync();
    Console.WriteLine("References: ok");
    return;
}

if (args is ["--editing-tools-contract-only"])
{
    await EditingToolsSmoke.RunAsync();
    Console.WriteLine("Editing tools: ok");
    return;
}

if (args is ["--typing-contract-only", .. var sampleFolder])
{
    await TypingSmoke.RunAsync();
    if (sampleFolder is [var samples])
        await TypingSmoke.RunPasswordFilesAsync(samples);
    return;
}

if (args is ["--story-contract-only"])
{
    await StorySmoke.RunAsync();
    return;
}

if (args is ["--table-object-contract-only"])
{
    await TableObjectSmoke.RunAsync();
    return;
}

if (args is ["--viewport-open-only", var viewportPath])
{
    await ViewportOpenSmoke.RunAsync(viewportPath);
    return;
}

bool testLivePdf = args.Length == 3 && args[2] == "--live-pdf";
await EditorLaunchSmoke.RunAsync();

if (args.Length != 2 && !testLivePdf)
    throw new ArgumentException("Pass a multipage HWP and a second HWPX path, optionally followed by --live-pdf.");

NativeWorkerDispatcher.CheckPrintPixels();
SelectionFormattingScheduleSmoke.Run();
PinchZoomSmoke.Run();
PresentationMetricsSmoke.Run();
DrawingInteractionSmoke.Run();
await StatusNavigationSmoke.RunAsync();
await MemoryPressureSmoke.RunAsync();
await StartupCapabilitySmoke.RunAsync();

var dispatcher = new NativeWorkerDispatcher();
try
{
    PageInfo first = await dispatcher.OpenAsync(args[0], CancellationToken.None);
    Assert(first.Page == 0 && first.PageCount >= 2, "multipage HWP");
    PageInfo second = await dispatcher.GetPageAsync(first, 1, CancellationToken.None);

    var overview = Visible(first, 0, 0, 1000, 1000, 1, 1);
    using var cancel = new CancellationTokenSource();
    Task<PageFrame> pending = dispatcher.RenderAsync(first, overview, cancel.Token);
    cancel.Cancel();
    try
    {
        // A very fast render may finish before cancellation was requested.
        CheckFrame(await pending, overview);
    }
    catch (OperationCanceledException)
    {
    }

    PageFrame firstFrame = CheckFrame(await dispatcher.RenderAsync(first, overview, CancellationToken.None), overview);
    var enlarged = Visible(second, 24.75, 101.25, 512, 384, 2, 1.5);
    PageFrame zoomFrame = CheckFrame(await dispatcher.RenderAsync(second, enlarged, CancellationToken.None), enlarged);
    Assert(zoomFrame.OriginX > 0 && zoomFrame.OriginY > 0, "scrolled raster origin");
    Assert(zoomFrame.PixelWidth / zoomFrame.DeviceScale < second.Width * 2, "viewport excludes hidden content");
    var reduced = Visible(first, 0, 0, 1000, 1000, 0.5, 1);
    PageFrame smallFrame = CheckFrame(await dispatcher.RenderAsync(first, reduced, CancellationToken.None), reduced);
    Assert(smallFrame.PixelWidth < firstFrame.PixelWidth && smallFrame.PixelHeight < firstFrame.PixelHeight,
        "zoom out renders a smaller page");

    var capped = Visible(second, 24.75, 101.25, 8000, 8000, 4, 3);
    Assert(capped.DeviceScale < 3, "visible region respects the raster budget");
    PageFrame largeFrame = CheckFrame(await dispatcher.RenderAsync(second, capped, CancellationToken.None), capped);
    Assert(largeFrame.Bgra.Length <= 16 * 1024 * 1024, "maximum byte length");
    Assert(PageViewport.Visible(second, second.Width * 4, 0, 512, 384, 4, 3) is null,
        "viewport outside the page skips rendering");

    await Reject(dispatcher.RenderAsync(second with { FontGeneration = second.FontGeneration + 1 },
        enlarged, CancellationToken.None), "stale font generation");
    await Reject(dispatcher.RenderAsync(second, enlarged with
    {
        Region = enlarged.Region with { Width = -1 },
    }, CancellationToken.None), "invalidArgument");

    string invalid = Path.GetTempFileName();
    try
    {
        await File.WriteAllTextAsync(invalid, "invalid HWP input");
        await Reject(dispatcher.OpenAsync(invalid, CancellationToken.None), "documentError");
    }
    finally
    {
        File.Delete(invalid);
    }

    PageFrame again = CheckFrame(await dispatcher.RenderAsync(first, overview, CancellationToken.None), overview);
    Assert(firstFrame.Bgra.AsSpan().SequenceEqual(again.Bgra), "rendering recovers after rejected requests");

    using var superseded = new CancellationTokenSource();
    Task<PageInfo> obsolete = dispatcher.OpenAsync(args[0], superseded.Token);
    superseded.Cancel();
    Task<PageInfo> newest = dispatcher.OpenAsync(args[1], CancellationToken.None);
    try
    {
        await obsolete;
    }
    catch (OperationCanceledException)
    {
    }

    PageInfo replacement = await newest;
    Assert(replacement.Target != first.Target, "replacement document has a different stamp");
    await Reject(dispatcher.RenderAsync(first, overview, CancellationToken.None), "stale or foreign document ID");
    var publicForm = Visible(replacement, 0, 0, 1000, 1000, 1, 1);
    PageFrame formFrame = CheckFrame(await dispatcher.RenderAsync(replacement, publicForm, CancellationToken.None),
        publicForm);
    Assert(!firstFrame.Bgra.AsSpan().SequenceEqual(formFrame.Bgra), "replacement renders its own pixels");

    await dispatcher.CloseDocumentAsync(CancellationToken.None);
    await Reject(dispatcher.RenderAsync(replacement, publicForm, CancellationToken.None), "no document is open");
    PageInfo reopened = await dispatcher.OpenAsync(args[0], CancellationToken.None);
    Assert(reopened.Target != first.Target && reopened.Target != replacement.Target, "reopen has a fresh target");
    PageFrame reopenFrame = CheckFrame(await dispatcher.RenderAsync(reopened, overview, CancellationToken.None),
        overview);
    Assert(firstFrame.Bgra.AsSpan().SequenceEqual(reopenFrame.Bgra), "reopen restores the same first page");
    Console.WriteLine($"HWP pages {first.Page + 1}/{second.Page + 1}; zoomed {zoomFrame.PixelWidth}x{zoomFrame.PixelHeight}; capped {largeFrame.PixelWidth}x{largeFrame.PixelHeight}");
    Console.WriteLine($"HWP first page BGRA SHA256 {Convert.ToHexString(SHA256.HashData(firstFrame.Bgra))}");
    Console.WriteLine($"HWPX first page BGRA SHA256 {Convert.ToHexString(SHA256.HashData(formFrame.Bgra))}");
}
finally
{
    await dispatcher.CloseAsync();
}

var shuttingDown = new NativeWorkerDispatcher();
using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
Task<PageInfo> opening = shuttingDown.OpenAsync(args[0], CancellationToken.None);
await shuttingDown.CloseAsync().WaitAsync(shutdownTimeout.Token);
try
{
    await opening;
}
catch (OperationCanceledException)
{
    Console.WriteLine("Pending open cancelled on shutdown.");
}

await EditorSmoke.RunAsync(args[1]);
await LocalAgentSmoke.CheckPageWorkerAsync(args[1]);
await DirectEditSmoke.RunAsync();
await StorySmoke.RunAsync();
await TypingSmoke.RunAsync();
await ReferenceSmoke.RunAsync();
await EditingToolsSmoke.RunAsync();
await SearchSmoke.RunAsync(args[1]);
await ProofreadingSmoke.RunAsync();
await SaveCopySmoke.RunAsync(args[1]);
await RecoverySmoke.RunAsync();
await LocalAgentSmoke.CheckLayoutReviewPolicyAsync();
await LocalAgentSmoke.CheckNativeLayoutReviewAsync();
await LocalAgentSmoke.RunAsync();
if (testLivePdf)
    await LivePdfSmoke.RunAsync(expectExport: true, multipageDocument: args[0]);

static PageViewport Visible(PageInfo page, double x, double y, double width, double height, double zoom, double scale) =>
    PageViewport.Visible(page, x, y, width, height, zoom, scale) ?? throw new Exception("No visible page.");

static PageFrame CheckFrame(PageFrame frame, PageViewport viewport)
{
    Assert(frame.PixelWidth > 0 && frame.PixelHeight > 0, "frame geometry");
    Assert(frame.Bgra.Length == frame.PixelWidth * frame.PixelHeight * 4, "packed BGRA");
    Assert(frame.OriginX == Math.Floor(viewport.Region.X * viewport.Scale) &&
        frame.OriginY == Math.Floor(viewport.Region.Y * viewport.Scale) &&
        frame.DeviceScale == viewport.DeviceScale, "raster stamp");
    return frame;
}

static async Task Reject(Task request, string message)
{
    try
    {
        await request;
        throw new Exception("Expected rejection: " + message);
    }
    catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal))
    {
        Console.WriteLine("Rejected: " + error.Message);
    }
}

static void Assert(bool condition, string check)
{
    if (!condition)
        throw new Exception("Failed: " + check);
}
