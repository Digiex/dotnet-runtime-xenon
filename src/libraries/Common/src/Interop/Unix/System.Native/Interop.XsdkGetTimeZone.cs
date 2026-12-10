// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

internal static partial class Interop
{
    internal static partial class Sys
    {
        // The Xbox 360's time zone (src/native/libs/System.Native/pal_xsdk.h): biases[3], dates[16], names[64].
        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_XsdkGetTimeZone")]
        internal static unsafe partial int XsdkGetTimeZone(int* biases, ushort* dates, char* names);
    }
}
