using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using GpuInterop.D3DDemo;

namespace GpuInterop
{
    public class App : Application
    {
        public DemoType DemoType { get; set; }
        internal bool SelfTest { get; set; }

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopLifetime)
            {
                desktopLifetime.MainWindow = DemoType == DemoType.D3D11Hdr
                    ? new D3D11HdrWindow(SelfTest ? code => desktopLifetime.Shutdown(code) : null)
                    : new MainWindow(DemoType);
            }
        }
    }
}
