using System;
using Avalonia;
using Avalonia.Logging;
using Avalonia.Vulkan;

namespace GpuInterop
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            var hdrDemo = args.AsSpan().Contains("--d3d-hdr");
            if (hdrDemo && !OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("The D3D11 HDR demo requires Windows.");

            var demoType = hdrDemo ? DemoType.D3D11Hdr
                : OperatingSystem.IsWindows() && args.AsSpan().Contains("--d3d") ? DemoType.D3D11
                : args.AsSpan().Contains("--dmabuf") ? DemoType.VulkanDmaBuf
                : DemoType.Vulkan;
            var selfTest = hdrDemo && args.AsSpan().Contains("--self-test");
            Environment.ExitCode = BuildAvaloniaAppCore(demoType, selfTest).StartWithClassicDesktopLifetime(args);
        }

        public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaAppCore(DemoType.Vulkan);

        private static AppBuilder BuildAvaloniaAppCore(DemoType demoType, bool selfTest = false) =>
            AppBuilder
                .Configure(() => new App { DemoType = demoType, SelfTest = selfTest })
                .UsePlatformDetect()
                .With(new Win32PlatformOptions
                {
                    RenderingMode = [demoType is DemoType.D3D11 or DemoType.D3D11Hdr
                        ? Win32RenderingMode.AngleEgl : Win32RenderingMode.Vulkan],
                    ColorMode = demoType == DemoType.D3D11Hdr ? Win32ColorMode.ExtendedLinear : Win32ColorMode.Standard
                })
                .With(new X11PlatformOptions
                {
                    // The dma-buf demo imports its rendered frames through the EGL/OpenGL
                    // compositor (EglExternalObjectsFeature), so it requires an EGL backend.
                    RenderingMode = [demoType == DemoType.VulkanDmaBuf ? X11RenderingMode.Egl : X11RenderingMode.Vulkan]
                })
                .With(new VulkanOptions
                {
                    VulkanInstanceCreationOptions = new VulkanInstanceCreationOptions
                    {
                        UseDebug = true
                    }
                })
#if DEBUG
                .WithDeveloperTools()
#endif
                .LogToTrace(LogEventLevel.Debug, "Vulkan");
    }
}
