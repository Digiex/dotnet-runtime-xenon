// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "pal_config.h"
#include "pal_xsdk.h"

#include <errno.h>
#include <string.h>

int SystemNative_XsdkPosixPath(char* path, size_t size)
{
    size_t length = strlen(path);
    if (path[0] != '/')
    {
        if (length + 2 > size)
        {
            errno = ERANGE;
            return -1;
        }
        memmove(path + 1, path, length + 1);
        path[0] = '/';
    }
    for (char* c = path; *c; c++)
    {
        if (*c == '\\')
            *c = '/';
    }
    return 0;
}
