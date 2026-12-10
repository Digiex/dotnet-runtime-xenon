// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Paths on the Xbox 360 (xsdk). Its drives are named, as in "game:\dir\file", and managed code on Unix takes only
// paths rooted at '/'. xsdk reads a drive anywhere in a path as starting it over, so "/game:/dir/file" is that file:
// managed code is given and gives paths of that form, which xsdk opens as they are. What xsdk hands back (getcwd,
// realpath) is put into it here.
#pragma once

#include "pal_compiler.h"

#include <stddef.h>
#include <stdint.h>

// Rewrites a path xsdk gave ("game:\dir") as managed code takes it ("/game:/dir"), in place: size is the buffer's
// size, which needs a byte more than the path's. Returns 0, or -1 with errno ERANGE if the buffer is too small.
int SystemNative_XsdkPosixPath(char* path, size_t size);

// Called as a descriptor is closed, so a socket's event port registration goes with it, as epoll's does
// (pal_networking_xsdk.c).
void SystemNative_XsdkForgetSocket(int fd);

// The console's time zone, as XAM's GetTimeZoneInformation gives it (Win32's TIME_ZONE_INFORMATION): biases holds
// the bias, the standard bias and the daylight bias, in minutes west of UTC; dates the standard date's eight
// SYSTEMTIME fields then the daylight date's; names the standard name's 32 UTF-16 units then the daylight name's.
// Returns GetTimeZoneInformation's answer (0 none, 1 standard, 2 daylight), or -1 when it failed.
PALEXPORT int32_t SystemNative_XsdkGetTimeZone(int32_t* biases, uint16_t* dates, uint16_t* names);
