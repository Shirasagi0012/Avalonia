using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Egl;
using Xunit;

namespace Avalonia.Skia.UnitTests.Gpu;

public unsafe class EglDisplayTests
{
    [ThreadStatic] private static bool _initialize;
    [ThreadStatic] private static int _initializations;
    [ThreadStatic] private static int _terminations;
    [ThreadStatic] private static IntPtr _terminatedDisplay;

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Failed_Construction_Terminates_Only_A_Self_Created_Display(bool create, bool initialize)
    {
        _initialize = initialize;
        _initializations = _terminations = 0;
        _terminatedDisplay = IntPtr.Zero;
        var options = new EglDisplayCreationOptions { Egl = CreateInterface() };

        var error = Assert.Throws<OpenGlException>(() =>
        {
            using var display = create ? new EglDisplay(options) : new EglDisplay((IntPtr)42, options);
        });

        Assert.Contains(initialize ? "No suitable EGL config" : "eglInitialize", error.Message);
        Assert.Equal(1, _initializations);
        Assert.Equal(create ? 1 : 0, _terminations);
        Assert.Equal(create ? (IntPtr)42 : IntPtr.Zero, _terminatedDisplay);
    }

    private static EglInterface CreateInterface() => new(name => name switch
    {
        "eglGetDisplay" => (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)&GetDisplay,
        "eglInitialize" => (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int*, int>)&Initialize,
        "eglTerminate" => (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, void>)&Terminate,
        "eglBindAPI" => (IntPtr)(delegate* unmanaged[Stdcall]<int, int>)&BindApi,
        "eglChooseConfig" => (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, IntPtr*, int, int*, int>)&ChooseConfig,
        _ => (IntPtr)(delegate* unmanaged[Stdcall]<int>)&UnusedEntryPoint
    });

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr GetDisplay(IntPtr nativeDisplay) => (IntPtr)42;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Initialize(IntPtr display, int* major, int* minor)
    {
        _initializations++;
        *major = 1;
        *minor = 5;
        return _initialize ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static void Terminate(IntPtr display)
    {
        _terminations++;
        _terminatedDisplay = display;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int BindApi(int api) => 1;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int ChooseConfig(IntPtr display, int* attributes, IntPtr* configs, int size, int* count)
    {
        *count = 0;
        return 1;
    }

    // All required symbols are bound; the other entry point used here is eglGetError.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int UnusedEntryPoint() => EglConsts.EGL_NOT_INITIALIZED;
}
