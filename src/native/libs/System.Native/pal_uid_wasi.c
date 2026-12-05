// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "pal_config.h"
#include "pal_safecrt.h"
#include "pal_uid.h"
#include "pal_utilities.h"

#include <assert.h>
#include <errno.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <sys/types.h>


#ifdef TARGET_XSDK
// A console title runs as the one account there is: user and group XsdkId, named "xbox", at home in the title's
// folder (game:, written as managed code takes paths).
enum { XsdkId = 1000 };
static const char XsdkUserName[] = "xbox";
static const char XsdkHome[] = "/game:/";

static int32_t XsdkPasswd(Passwd* pwd, char* buf, int32_t buflen)
{
    if ((size_t)buflen < sizeof(XsdkUserName) + sizeof(XsdkHome))
        return ERANGE;
    memcpy(buf, XsdkUserName, sizeof(XsdkUserName));
    memcpy(buf + sizeof(XsdkUserName), XsdkHome, sizeof(XsdkHome));
    pwd->Name = buf;
    pwd->Password = buf + sizeof(XsdkUserName) - 1;
    pwd->UserId = XsdkId;
    pwd->GroupId = XsdkId;
    pwd->UserInfo = pwd->Password;
    pwd->HomeDirectory = buf + sizeof(XsdkUserName);
    pwd->Shell = pwd->Password;
    return 0;
}

// -1: no such user (pal_uid.h).
int32_t SystemNative_GetPwUidR(uint32_t uid, Passwd* pwd, char* buf, int32_t buflen)
{
    assert(pwd != NULL);
    assert(buf != NULL);
    assert(buflen >= 0);

    return uid == XsdkId ? XsdkPasswd(pwd, buf, buflen) : -1;
}

int32_t SystemNative_GetPwNamR(const char* name, Passwd* pwd, char* buf, int32_t buflen)
{
    assert(pwd != NULL);
    assert(buf != NULL);
    assert(buflen >= 0);

    return name != NULL && strcmp(name, XsdkUserName) == 0 ? XsdkPasswd(pwd, buf, buflen) : -1;
}

uint32_t SystemNative_GetEUid(void)
{
    return XsdkId;
}

uint32_t SystemNative_GetEGid(void)
{
    return XsdkId;
}

// newlib declares these and xsdk doesn't define them; OpenSSL's OPENSSL_issetugid calls them. The same one account.
uid_t getuid(void)
{
    return XsdkId;
}

uid_t geteuid(void)
{
    return XsdkId;
}

gid_t getgid(void)
{
    return XsdkId;
}

gid_t getegid(void)
{
    return XsdkId;
}
#else
int32_t SystemNative_GetPwUidR(uint32_t uid, Passwd* pwd, char* buf, int32_t buflen)
{
    assert(pwd != NULL);
    assert(buf != NULL);
    assert(buflen >= 0);

    return EINVAL;
}

int32_t SystemNative_GetPwNamR(const char* name, Passwd* pwd, char* buf, int32_t buflen)
{
    assert(pwd != NULL);
    assert(buf != NULL);
    assert(buflen >= 0);

    return EINVAL;
}

uint32_t SystemNative_GetEUid(void)
{
    return EINVAL;
}

uint32_t SystemNative_GetEGid(void)
{
    return EINVAL;
}
#endif

int32_t SystemNative_SetEUid(uint32_t euid)
{
    return EINVAL;
}
int32_t SystemNative_GetGroupList(const char* name, uint32_t group, uint32_t* groups, int32_t* ngroups)
{
    assert(name != NULL);
    assert(groups != NULL);
    assert(ngroups != NULL);
    assert(*ngroups >= 0);
    return EINVAL;
}

int32_t SystemNative_GetGroups(int32_t ngroups, uint32_t* groups)
{
    assert(ngroups >= 0);
    assert(groups != NULL);

    return EINVAL;
}

char* SystemNative_GetGroupName(uint32_t gid)
{
    return NULL;
}
