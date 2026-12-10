// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "pal_config.h"
#include "pal_xsdk.h"

#include <errno.h>
#include <string.h>
#include <xsdk/kernel.h>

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

int32_t SystemNative_XsdkGetTimeZone(int32_t* biases, uint16_t* dates, uint16_t* names)
{
    TIME_ZONE_INFORMATION zone;
    memset(&zone, 0, sizeof(zone));
    uint32_t id = GetTimeZoneInformation(&zone);
    if (id == TIME_ZONE_ID_INVALID)
    {
        return -1;
    }
    biases[0] = zone.bias;
    biases[1] = zone.standard_bias;
    biases[2] = zone.daylight_bias;
    const SYSTEMTIME* const parts[2] = { &zone.standard_date, &zone.daylight_date };
    for (int i = 0; i < 2; i++)
    {
        const SYSTEMTIME* date = parts[i];
        uint16_t* out = dates + i * 8;
        out[0] = date->year;
        out[1] = date->month;
        out[2] = date->day_of_week;
        out[3] = date->day;
        out[4] = date->hour;
        out[5] = date->minute;
        out[6] = date->second;
        out[7] = date->milliseconds;
    }
    memcpy(names, zone.standard_name, sizeof(zone.standard_name));
    memcpy(names + TIME_ZONE_NAME_CHARS, zone.daylight_name, sizeof(zone.daylight_name));
    return (int32_t)id;
}
