using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.OpenGL.Egl;
using Xunit;

namespace Avalonia.Skia.UnitTests.Gpu;

public unsafe class EglInterfaceTests
{
    private const int Format = 0x34325241;
    private const uint Sentinel = 0xabcdef01;

    [Fact]
    public void Modifier_Count_Query_Accepts_Null_Output_Arrays()
    {
        var egl = CreateInterface();

        Assert.True(egl.QueryDmaBufModifiersEXT((IntPtr)1, Format, 0, null, null, out var count));
        Assert.Equal(3, count);
    }

    [Fact]
    public void Modifier_Query_Returns_Contiguous_32Bit_EglBoolean_Values()
    {
        var egl = CreateInterface();
        var externalOnly = new uint[] { Sentinel, Sentinel, Sentinel, Sentinel, Sentinel };
        var modifiers = new ulong[3];

        fixed (uint* flags = externalOnly)
        fixed (ulong* values = modifiers)
        {
            Assert.True(egl.QueryDmaBufModifiersEXT((IntPtr)1, Format, 3, values, flags + 1, out var count));
            Assert.Equal(3, count);
        }

        Assert.Equal(new uint[] { Sentinel, 1, 0, 1, Sentinel }, externalOnly);
        Assert.Equal(new ulong[] { 0x100000000, 0x100000001, 0x100000002 }, modifiers);
    }

    private static EglInterface CreateInterface() => new(name => name == "eglQueryDmaBufModifiersEXT"
        ? (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int, ulong*, uint*, int*, int>)&QueryModifiers
        : (IntPtr)(delegate* unmanaged[Stdcall]<int>)&UnusedEntryPoint);

    // The interface binds all required symbols; only the modifier query is invoked.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int UnusedEntryPoint() => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int QueryModifiers(IntPtr display, int format, int maxModifiers, ulong* modifiers,
        uint* externalOnly, int* count)
    {
        if (display != (IntPtr)1 || format != Format)
            return 0;

        *count = maxModifiers == 0 ? 3 : Math.Min(maxModifiers, 3);
        for (var i = 0; i < Math.Min(maxModifiers, 3); i++)
        {
            modifiers[i] = 0x100000000 + (ulong)i;
            if (externalOnly != null)
                externalOnly[i] = i == 1 ? 0u : 1u;
        }
        return 1;
    }
}
