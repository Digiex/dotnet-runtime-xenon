// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The Xbox 360's drives, through xsdk (src/mono/xsdk).

#include "pal_config.h"
#include "pal_mount.h"
#include "pal_utilities.h"

#include <assert.h>
#include <ctype.h>
#include <errno.h>
#include <string.h>
#include <sys/statvfs.h>
#include <xsdk/file.h>

int32_t SystemNative_GetAllMountPoints(MountPointFound onFound, void* context)
{
    // xsdk's names for the console's drives, as paths to managed code. One with nothing in it has no size.
    static const char* const drives[] = { "/hdd:/", "/usb0:/", "/usb1:/", "/usb2:/", "/mu0:/", "/mu1:/", "/dvd:/" };
    for (size_t i = 0; i < ARRAY_SIZE(drives); i++)
    {
        struct statvfs stats;
        if (statvfs(drives[i], &stats) == 0)
        {
            onFound(context, drives[i]);
        }
    }
    return 0;
}

int32_t SystemNative_GetSpaceInfoForMountPoint(const char* name, MountPointInformation* mpi)
{
    assert(name != NULL);
    assert(mpi != NULL);

    struct statvfs stats;
    int result = statvfs(name, &stats);
    if (result != 0)
    {
        memset(mpi, 0, sizeof(MountPointInformation));
        return result;
    }
    uint64_t unit = stats.f_frsize;
    mpi->AvailableFreeSpace = unit * stats.f_bavail;
    mpi->TotalFreeSpace = unit * stats.f_bfree;
    mpi->TotalSize = unit * stats.f_blocks;
    return 0;
}

int32_t
SystemNative_GetFileSystemTypeNameForMountPoint(const char* name, char* formatNameBuffer, int32_t bufferLength, int64_t* formatType)
{
    assert((formatNameBuffer != NULL) && (formatType != NULL));
    assert(bufferLength > 0);

    *formatType = -1;
    if (xsdk_file_system_name(name, formatNameBuffer, (size_t)bufferLength) != 0)
    {
        return -1;
    }
    // In lower case, as a Unix's file systems are named to managed code.
    for (char* c = formatNameBuffer; *c; c++)
    {
        *c = (char)tolower((unsigned char)*c);
    }
    return 0;
}
