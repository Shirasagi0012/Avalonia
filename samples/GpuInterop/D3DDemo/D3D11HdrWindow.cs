using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using GpuInterop.VulkanDemo;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using SkiaSharp;
using static Silk.NET.Core.Native.SilkMarshal;

namespace GpuInterop.D3DDemo;

internal sealed class D3D11HdrWindow : Window
{
    private const string HandleType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
    private const int PatchSize = 32;
    private const int TextureWidth = 3 * PatchSize;
    private const byte OverlayAlpha = 128;
    private static readonly Vector4 s_wideGamutRed = new(1.225f, -0.042f, -0.020f, 1);
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private readonly Border _imageHost = new();
    private readonly PatchProbe _probe = new();
    private readonly TextBlock _status = new() { Text = "Importing D3D11 texture…", TextWrapping = TextWrapping.Wrap };
    private readonly Action<int>? _exit;
    private CompositionDrawingSurface? _drawingSurface;

    public D3D11HdrWindow(Action<int>? exit)
    {
        _exit = exit;
        Title = "D3D11 HDR texture import";
        Width = 640;
        Height = 350;
        MinWidth = 450;
        MinHeight = 330;

        var overlay = new Border { Background = new SolidColorBrush(Color.FromArgb(OverlayAlpha, 255, 255, 255)) };
        var patches = new Grid { RowDefinitions = new RowDefinitions("*,*"), Height = 160 };
        Grid.SetRowSpan(_imageHost, 2);
        Grid.SetRowSpan(_probe, 2);
        patches.Children.Add(_imageHost);
        patches.Children.Add(overlay);
        patches.Children.Add(_probe);

        var labels = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*") };
        foreach (var label in new[] { "SDR white", "HDR white", "Wide-gamut red" })
        {
            var text = new TextBlock { Text = label, TextAlignment = TextAlignment.Center };
            Grid.SetColumn(text, labels.Children.Count);
            labels.Children.Add(text);
        }

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "50% SDR white covers the upper half of the shared HDR texture." },
                patches,
                labels,
                _status
            }
        };
        Opened += RunProbe;
        Closed += (_, _) => _drawingSurface?.Dispose();
    }

    private async void RunProbe(object? sender, EventArgs args)
    {
        var exitCode = 1;
        try
        {
            var compositor = ElementComposition.GetElementVisual(_imageHost)!.Compositor;
            var interop = await compositor.TryGetCompositionGpuInterop();
            if (interop?.DeviceLuid is not { Length: 8 } luid ||
                !interop.GetSynchronizationCapabilities(HandleType)
                    .HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex))
                throw new InvalidOperationException("The active graphics backend does not support D3D11 keyed-mutex import.");

            var display = PlatformImpl?.TryGetFeature<IPlatformSurfaceColorVolumeFeature>()?.PreferredColorVolume;
            if (display?.HeadroomRatio is not > 1)
                throw new InvalidOperationException("Enable Use HDR in Windows for the display showing this window.");

            var drawingSurface = _drawingSurface = compositor.CreateDrawingSurface();
            var visual = compositor.CreateSurfaceVisual();
            visual.Surface = drawingSurface;
            void UpdateVisualSize()
            {
                var size = _imageHost.Bounds.Size;
                visual.Size = new Vector2((float)size.Width, (float)size.Height);
            }

            UpdateVisualSize();
            _imageHost.SizeChanged += (_, _) => UpdateVisualSize();
            ElementComposition.SetElementChildVisual(_imageHost, visual);

            using var device = D3DMemoryHelper.CreateDeviceByLuid(MemoryMarshal.Read<Luid>(luid));
            using var texture = CreateTexture(device);
            using var mutex = texture.QueryInterface<IDXGIKeyedMutex>();
            await using (var imported = interop.ImportImage(GetSharedHandle(texture), new PlatformGraphicsExternalImageProperties
            {
                Width = TextureWidth,
                Height = PatchSize,
                Format = PlatformGraphicsExternalImageFormat.R16G16B16A16Float,
                ColorSpace = PlatformColorSpace.ScRgbLinear,
                TopLeftOrigin = true
            }))
            {
                await imported.ImportCompleted.WaitAsync(s_timeout);
                // Reuse the same handle for a second frame, as a video producer would.
                foreach (var peak in new[] { 2f, 3f })
                {
                    UploadPatches(device, texture, mutex, peak);
                    await drawingSurface.UpdateWithKeyedMutexAsync(imported, 1, 0).WaitAsync(s_timeout);
                    await _probe.CheckAsync(peak).WaitAsync(s_timeout);
                }
            }

            _status.Text = FormattableString.Invariant(
                $"Passed. SDR white {display.Value.ReferenceWhiteNits:F0} nit · available HDR headroom {display.Value.HeadroomRatio:F2}×");
            exitCode = 0;
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            Console.Error.WriteLine(ex);
        }

        Console.WriteLine(_status.Text);
        _exit?.Invoke(exitCode);
    }

    private static unsafe ComPtr<ID3D11Texture2D> CreateTexture(ComPtr<ID3D11Device> device)
    {
        var description = new Texture2DDesc
        {
            Width = TextureWidth,
            Height = PatchSize,
            Format = Format.FormatR16G16B16A16Float,
            MipLevels = 1,
            ArraySize = 1,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
            MiscFlags = (uint)ResourceMiscFlag.SharedKeyedmutex
        };
        ComPtr<ID3D11Texture2D> texture = default;
        ThrowHResult(device.CreateTexture2D(&description, (SubresourceData*)null, texture.GetAddressOf()));
        return texture;
    }

    private static unsafe PlatformHandle GetSharedHandle(ComPtr<ID3D11Texture2D> texture)
    {
        using var resource = texture.QueryInterface<IDXGIResource>();
        void* handle = null;
        ThrowHResult(resource.GetSharedHandle(ref handle));
        return new PlatformHandle((nint)handle, HandleType);
    }

    private static unsafe void UploadPatches(ComPtr<ID3D11Device> device, ComPtr<ID3D11Texture2D> texture,
        ComPtr<IDXGIKeyedMutex> mutex, float peak)
    {
        var colors = new[] { Vector4.One, new Vector4(peak, peak, peak, 1), s_wideGamutRed };
        var pixels = new Half[TextureWidth * PatchSize * 4];
        for (var y = 0; y < PatchSize; y++)
        {
            for (var x = 0; x < TextureWidth; x++)
            {
                var index = (y * TextureWidth + x) * 4;
                var color = colors[x / PatchSize];
                pixels[index] = (Half)color.X;
                pixels[index + 1] = (Half)color.Y;
                pixels[index + 2] = (Half)color.Z;
                pixels[index + 3] = (Half)color.W;
            }
        }

        using ComPtr<ID3D11DeviceContext> context = default;
        device.GetImmediateContext(context.GetAddressOf());
        var acquired = mutex.AcquireSync(0, 2000);
        if (acquired != 0)
            throw new InvalidOperationException($"Could not acquire the producer mutex (0x{acquired:X8}).");
        try
        {
            fixed (Half* data = pixels)
                context.UpdateSubresource(texture, 0, null, data, TextureWidth * 4 * sizeof(ushort), 0);
            context.Flush();
        }
        finally
        {
            ThrowHResult(mutex.ReleaseSync(1));
        }
    }

    private sealed class PatchProbe : Control
    {
        private (float Peak, TaskCompletionSource Completion)? _request;

        public Task CheckAsync(float peak)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _request = (peak, completion);
            InvalidateVisual();
            return completion.Task;
        }

        public override void Render(DrawingContext context)
        {
            if (_request is { } request && !request.Completion.Task.IsCompleted)
                context.Custom(new Readback(new Rect(Bounds.Size), request.Peak, request.Completion));
        }
    }

    private sealed class Readback(Rect bounds, float peak, TaskCompletionSource completion) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (completion.Task.IsCompleted)
                return;

            try
            {
                using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
                if (lease?.SkSurface is not { } surface || !lease.ColorFormat.IsExtendedRange)
                    throw new InvalidOperationException($"Expected an HDR drawing surface, got {lease?.ColorFormat}.");

                using var linear = SKColorSpace.CreateSrgbLinear();
                var matrix = lease.SkCanvas.TotalMatrix;
                var white = ReadPixel(surface, linear, matrix, 1f / 6f, 0.75f);
                var highlight = ReadPixel(surface, linear, matrix, 0.5f, 0.75f);
                var red = ReadPixel(surface, linear, matrix, 5f / 6f, 0.75f);
                var overlay = ReadPixel(surface, linear, matrix, 0.5f, 0.25f);

                var alpha = OverlayAlpha / 255f;
                var encodedPeak = 1.055f * MathF.Pow(peak, 1f / 2.4f) - 0.055f;
                var encodedBlend = alpha + (1 - alpha) * encodedPeak;
                var mixed = MathF.Pow((encodedBlend + 0.055f) / 1.055f, 2.4f);

                Console.WriteLine(FormattableString.Invariant(
                    $"[HDR import] {lease.ColorFormat}, {peak:F0}× frame · white {white.X:F4} · peak {highlight.X:F4} · wide-gamut RGB ({red.X:F4}, {red.Y:F4}, {red.Z:F4}) · overlay {overlay.X:F4}"));
                CheckPixel("SDR white", white, Vector4.One);
                CheckPixel("HDR white", highlight, new Vector4(peak, peak, peak, 1));
                CheckPixel("Wide-gamut red", red, s_wideGamutRed);
                CheckPixel("50% SDR overlay", overlay, new Vector4(mixed, mixed, mixed, 1));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        private unsafe Vector4 ReadPixel(SKSurface surface, SKColorSpace linear, SKMatrix matrix, float x, float y)
        {
            var position = matrix.MapPoint((float)bounds.Width * x, (float)bounds.Height * y);
            var info = new SKImageInfo(1, 1, SKColorType.RgbaF32, SKAlphaType.Premul, linear);
            Vector4 pixel = default;
            if (!surface.ReadPixels(info, (nint)(&pixel), info.RowBytes, (int)position.X, (int)position.Y))
                throw new InvalidOperationException("Could not read the HDR compositor pixel.");
            return pixel;
        }

        private static void CheckPixel(string label, Vector4 actual, Vector4 expected)
        {
            if (!(Vector4.Distance(actual, expected) <= 0.02f))
                throw new InvalidOperationException($"{label}: got {actual}, expected {expected}.");
        }
    }
}
