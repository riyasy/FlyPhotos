#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace FlyPhotos.Infra.Interop;

/// <summary>An int a native decoder polls to stop early (LibRaw's develop, libjxl's input loop).</summary>
internal static class NativeCancelFlag
{
    /// <summary>Runs <paramref name="call"/> with a flag set to 1 when <paramref name="ct"/> is cancelled; with
    /// <see cref="IntPtr.Zero"/> when it can't be.</summary>
    /// <remarks>The registration is disposed (waiting out a running callback) before the flag is freed.</remarks>
    public static T Run<T>(CancellationToken ct, Func<IntPtr, T> call)
    {
        if (!ct.CanBeCanceled) return call(IntPtr.Zero);
        var flag = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(flag, 0);
        try
        {
            using (ct.Register(() => Marshal.WriteInt32(flag, 1)))
                return call(flag);
        }
        finally
        {
            Marshal.FreeHGlobal(flag);
        }
    }
}
