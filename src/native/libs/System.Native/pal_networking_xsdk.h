// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// What pal_networking.c needs that xsdk's sockets (IPv4 TCP and UDP over the Xbox 360's Winsock) don't have: the
// names, so the code builds, and pal_networking_xsdk.c behind the calls. The console has no IPv6, no Unix domain
// sockets and no ancillary data: their types are here, but socket() refuses those families (EAFNOSUPPORT), so managed
// code finds them unsupported, as it does on other systems without them.
#pragma once

#include "pal_networking.h"
#include <stddef.h>
#include <stdint.h>
#include <sys/types.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <netdb.h>

// xsdk names these in enums, which #ifdef doesn't see: pal_networking.c leaves out what they guard (peeks, so zero-byte
// receives, which SslStream makes; linger, broadcast and address reuse; the socket's type) unless each is a macro too.
#define MSG_OOB MSG_OOB
#define MSG_PEEK MSG_PEEK
#define SO_REUSEADDR SO_REUSEADDR
#define SO_KEEPALIVE SO_KEEPALIVE
#define SO_BROADCAST SO_BROADCAST
#define SO_LINGER SO_LINGER
#define SO_SNDBUF SO_SNDBUF
#define SO_RCVBUF SO_RCVBUF
#define SO_SNDTIMEO SO_SNDTIMEO
#define SO_RCVTIMEO SO_RCVTIMEO
#define SO_TYPE SO_TYPE
#define EAI_FAIL EAI_FAIL

#define AF_UNIX 1
#define PF_UNIX AF_UNIX
struct sockaddr_un
{
    sa_family_t sun_family;
    char sun_path[108];
};

// Winsock's value for it, which the console's sockets refuse.
#define AF_INET6 23
#define PF_INET6 AF_INET6
#define INET6_ADDRSTRLEN 46
struct in6_addr
{
    uint8_t s6_addr[16];
};
struct sockaddr_in6
{
    sa_family_t sin6_family;
    in_port_t sin6_port;
    uint32_t sin6_flowinfo;
    struct in6_addr sin6_addr;
    uint32_t sin6_scope_id;
};
#define IPPROTO_IPV6 41

// Scatter/gather and ancillary data: sendmsg and recvmsg below move the buffers through one send or receive, and
// carry no control messages.
struct iovec
{
    void* iov_base;
    size_t iov_len;
};
struct msghdr
{
    void* msg_name;
    socklen_t msg_namelen;
    struct iovec* msg_iov;
    size_t msg_iovlen;
    void* msg_control;
    size_t msg_controllen;
    int msg_flags;
};
struct cmsghdr
{
    size_t cmsg_len;
    int cmsg_level;
    int cmsg_type;
};
#define CMSG_ALIGN(length) (((length) + sizeof(size_t) - 1) & ~(sizeof(size_t) - 1))
#define CMSG_SPACE(length) (CMSG_ALIGN(sizeof(struct cmsghdr)) + CMSG_ALIGN(length))
#define CMSG_LEN(length) (CMSG_ALIGN(sizeof(struct cmsghdr)) + (length))
#define CMSG_DATA(header) ((unsigned char*)(header) + CMSG_ALIGN(sizeof(struct cmsghdr)))
#define CMSG_FIRSTHDR(message) ((struct cmsghdr*)NULL)
#define CMSG_NXTHDR(message, header) ((struct cmsghdr*)NULL)
#define MSG_TRUNC 0x0100
#define MSG_CTRUNC 0x0200
#define MSG_DONTWAIT 0
#define MSG_DONTROUTE 0x4
// sendmsg and recvmsg take any number of buffers.
#define IOV_MAX 1024

// Options with Winsock's values, which xsdk's setsockopt and getsockopt hand to the console's Winsock as they are: it
// takes some and refuses the rest (ENOPROTOOPT).
#define SO_ACCEPTCONN 0x0002
#define IPPROTO_ICMP 1
#define IPPROTO_RAW 255
#define IP_OPTIONS 1
#define IP_HDRINCL 2
#define IP_TOS 3
#define IP_TTL 4
#define IP_MULTICAST_IF 9
#define IP_MULTICAST_TTL 10
#define IP_MULTICAST_LOOP 11
#define IP_ADD_MEMBERSHIP 12
#define IP_DROP_MEMBERSHIP 13
// Winsock's IP_PKTINFO, under the name pal_networking.c's own in_pktinfo (for systems without one) uses.
#define IP_RECVDSTADDR 19
#define IPV6_UNICAST_HOPS 4
#define IPV6_MULTICAST_IF 9
#define IPV6_MULTICAST_HOPS 10
#define IPV6_MULTICAST_LOOP 11
#define IPV6_ADD_MEMBERSHIP 12
#define IPV6_DROP_MEMBERSHIP 13
#define IPV6_PKTINFO 19
#define IPV6_RECVPKTINFO IPV6_PKTINFO
#define IPV6_HOPLIMIT 21
#define IPV6_V6ONLY 27
struct ip_mreq
{
    struct in_addr imr_multiaddr;
    struct in_addr imr_interface;
};
struct ipv6_mreq
{
    struct in6_addr ipv6mr_multiaddr;
    unsigned int ipv6mr_interface;
};
struct in6_pktinfo
{
    struct in6_addr ipi6_addr;
    unsigned int ipi6_ifindex;
};

// The resolver's h_errno values, which pal_networking.c maps.
#define HOST_NOT_FOUND 1
#define TRY_AGAIN 2
#define NO_RECOVERY 3
#define NO_DATA 4
#define NO_ADDRESS NO_DATA

#define _POSIX_HOST_NAME_MAX 255

// ioctl for sockets: FIONREAD by peeking, SIOCATMARK as never at the mark (no out-of-band data).
#define FIONREAD 0x4004667F
#define SIOCATMARK 0x40047307

// The console has one network interface and no names for it.
#define if_nametoindex(name) ((void)(name), 0u)

// The calls pal_networking.c makes, in pal_networking_xsdk.c: IPv4 sockets only; sendmsg and recvmsg; ioctl; a host
// name; and transfers and connects that, when they would block, have the event port watch the socket again.
int SystemNative_XsdkSocket(int domain, int type, int protocol);
ssize_t SystemNative_XsdkSendMessage(int fd, const struct msghdr* message, int flags);
ssize_t SystemNative_XsdkReceiveMessage(int fd, struct msghdr* message, int flags);
int SystemNative_XsdkIoctl(int fd, unsigned long request, void* argument);
int SystemNative_XsdkGetHostName(char* name, size_t length);
ssize_t SystemNative_XsdkSend(int fd, const void* buffer, size_t length, int flags);
ssize_t SystemNative_XsdkReceive(int fd, void* buffer, size_t length, int flags);
ssize_t SystemNative_XsdkSendTo(
    int fd, const void* buffer, size_t length, int flags, const struct sockaddr* to, socklen_t toLength);
ssize_t SystemNative_XsdkReceiveFrom(
    int fd, void* buffer, size_t length, int flags, struct sockaddr* from, socklen_t* fromLength);
int SystemNative_XsdkAccept(int fd, struct sockaddr* address, socklen_t* length);
int SystemNative_XsdkConnect(int fd, const struct sockaddr* address, socklen_t length);
#ifndef PAL_NETWORKING_XSDK_IMPLEMENTATION
#define socket(domain, type, protocol) SystemNative_XsdkSocket(domain, type, protocol)
#define sendmsg(fd, message, flags) SystemNative_XsdkSendMessage(fd, message, flags)
#define recvmsg(fd, message, flags) SystemNative_XsdkReceiveMessage(fd, message, flags)
#define ioctl(fd, request, argument) SystemNative_XsdkIoctl(fd, request, argument)
#define gethostname(name, length) SystemNative_XsdkGetHostName(name, length)
#define send(fd, buffer, length, flags) SystemNative_XsdkSend(fd, buffer, length, flags)
#define recv(fd, buffer, length, flags) SystemNative_XsdkReceive(fd, buffer, length, flags)
#define sendto(fd, buffer, length, flags, to, toLength) SystemNative_XsdkSendTo(fd, buffer, length, flags, to, toLength)
#define recvfrom(fd, buffer, length, flags, from, fromLength) \
    SystemNative_XsdkReceiveFrom(fd, buffer, length, flags, from, fromLength)
#define accept(fd, address, length) SystemNative_XsdkAccept(fd, address, length)
#define connect(fd, address, length) SystemNative_XsdkConnect(fd, address, length)
#endif

// The event port, with poll (pal_networking.c's epoll and kqueue branches are the models).
int32_t SystemNative_XsdkCreateSocketEventPort(int32_t* port);
int32_t SystemNative_XsdkCloseSocketEventPort(int32_t port);
int32_t SystemNative_XsdkChangeSocketEventRegistration(int32_t port, int32_t socket, int32_t events, uintptr_t data);
int32_t SystemNative_XsdkWaitForSocketEvents(int32_t port, SocketEvent* buffer, int32_t* count);
