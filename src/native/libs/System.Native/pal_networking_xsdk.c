// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Sockets on the Xbox 360 (xsdk), under pal_networking.c: what xsdk's IPv4 Winsock layer lacks, built from what it
// has (pal_networking_xsdk.h names it all).
//
// The event port. The managed socket engine registers each socket once, for reading and writing, and expects epoll's
// edge-triggered reports: an event when a socket becomes ready, not for as long as it stays ready. xsdk has poll,
// which reports readiness for as long as it lasts, so a socket's events are reported once and then left out of the
// wait until a send, receive, accept or connect on it would block (EAGAIN, EINPROGRESS): the moment managed code
// starts waiting for the next one, as it would for an edge.
//
// Waking. XAM's select waits on sockets only, so a socket watched again while the port's thread is in a poll would wait
// for the poll to end, and at the title's 63 KB receive buffer a connection drains its window in about 6 ms: with 5 ms
// slices HttpClient read 3.2 MB/s from the LAN (CONSOLE.md, "The event port's wake"). Each port has
// a datagram socket of its own on 0.0.0.0 that every poll includes; watching a socket again sends it a byte on
// 127.0.0.1 while the port's thread polls, so the poll ends at once and the next takes the socket in. Slices remain for
// a port whose wake socket couldn't be made, didn't hear itself or failed, and where PollSlice waits out a slice
// without polling (more sockets than one set holds, or a refused set).

#define PAL_NETWORKING_XSDK_IMPLEMENTATION
#include "pal_config.h"
#include "pal_errno.h"
#include "pal_networking.h"
#include "pal_networking_xsdk.h"
#include "pal_xsdk.h"

#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

enum
{
    MaxPorts = 8,
    // How long one poll of a wait lasts, so sockets watched again join it.
    PollSliceMilliseconds = 5,
    // The most sockets one poll takes: XAM's select sets hold 64 (WSA_FD_SET_SOCKETS).
    PollGroupSockets = 64,
    // The most FIONREAD counts.
    PeekBytes = 64 * 1024,
};

typedef struct
{
    int fd;
    uintptr_t data;
    int32_t interest; // SocketEvents_SA_READ and SA_WRITE, as registered
    int32_t armed;    // those not reported since the socket last would have blocked
} Watch;

typedef struct
{
    bool open;
    Watch* watches;
    int count;
    int capacity;
    // The wake socket, -1 without one, and its address on 127.0.0.1.
    int wake;
    struct sockaddr_in wakeTo;
    // Under s_lock: the port's thread is building or waiting in a poll; a wake was sent and not yet read.
    bool polling;
    bool wakeSent;
} Port;

static Port s_ports[MaxPorts];
static pthread_mutex_t s_lock = PTHREAD_MUTEX_INITIALIZER;

static Port* OpenPort(int32_t port)
{
    return port >= 0 && port < MaxPorts && s_ports[port].open ? &s_ports[port] : NULL;
}

static Watch* FindWatch(Port* port, int fd)
{
    for (int i = 0; i < port->count; i++)
    {
        if (port->watches[i].fd == fd)
            return &port->watches[i];
    }
    return NULL;
}

static void RemoveWatch(Port* port, Watch* watch)
{
    *watch = port->watches[--port->count];
}

// Under s_lock: ends the port's poll, if its thread is in one, so the next takes in what was just watched.
static void WakePort(Port* port)
{
    if (port->wake < 0 || !port->polling || port->wakeSent)
        return;
    char byte = 0;
    if (sendto(port->wake, &byte, 1, 0, (const struct sockaddr*)&port->wakeTo, sizeof(port->wakeTo)) == 1)
        port->wakeSent = true;
}

// Reads what woke the port, without waiting.
static void DrainWake(int wake)
{
    char bytes[16];
    while (recv(wake, bytes, sizeof(bytes), 0) > 0)
    {
    }
}

// A datagram socket on 0.0.0.0 that hears itself on 127.0.0.1, or -1.
static int MakeWake(struct sockaddr_in* to)
{
    int wake = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (wake < 0)
        return -1;
    struct sockaddr_in any;
    memset(&any, 0, sizeof(any));
    any.sin_family = AF_INET;
    socklen_t length = sizeof(any);
    if (bind(wake, (struct sockaddr*)&any, sizeof(any)) != 0 ||
        getsockname(wake, (struct sockaddr*)&any, &length) != 0 ||
        fcntl(wake, F_SETFL, O_NONBLOCK) != 0)
    {
        close(wake);
        return -1;
    }
    memset(to, 0, sizeof(*to));
    to->sin_family = AF_INET;
    to->sin_port = any.sin_port;
    to->sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    char byte = 0;
    struct pollfd heard = { .fd = wake, .events = POLLIN };
    if (sendto(wake, &byte, 1, 0, (const struct sockaddr*)to, sizeof(*to)) != 1 || poll(&heard, 1, 500) != 1 ||
        !(heard.revents & POLLIN))
    {
        static bool logged;
        if (!logged)
        {
            logged = true;
            fprintf(stderr, "System.Native (xsdk): the event port's wake socket didn't hear itself; polling in slices\n");
        }
        close(wake);
        return -1;
    }
    DrainWake(wake);
    return wake;
}

// Watches a socket again for the events given, in whichever port has it.
static void WatchAgain(int fd, int32_t events)
{
    pthread_mutex_lock(&s_lock);
    for (int i = 0; i < MaxPorts; i++)
    {
        Watch* watch = s_ports[i].open ? FindWatch(&s_ports[i], fd) : NULL;
        if (watch != NULL)
        {
            int32_t armed = watch->armed | (events & watch->interest);
            if (armed != watch->armed)
            {
                watch->armed = armed;
                WakePort(&s_ports[i]);
            }
        }
    }
    pthread_mutex_unlock(&s_lock);
}

static void WatchAgainIfBlocked(int fd, bool failed, int32_t events)
{
    if (failed && (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINPROGRESS))
    {
        int blocked = errno;
        WatchAgain(fd, events);
        errno = blocked;
    }
}

int32_t SystemNative_XsdkCreateSocketEventPort(int32_t* port)
{
    // Made outside the lock: it waits to hear itself.
    struct sockaddr_in wakeTo;
    int wake = MakeWake(&wakeTo);
    pthread_mutex_lock(&s_lock);
    for (int i = 0; i < MaxPorts; i++)
    {
        if (!s_ports[i].open)
        {
            memset(&s_ports[i], 0, sizeof(s_ports[i]));
            s_ports[i].open = true;
            s_ports[i].wake = wake;
            s_ports[i].wakeTo = wakeTo;
            *port = i;
            pthread_mutex_unlock(&s_lock);
            return Error_SUCCESS;
        }
    }
    pthread_mutex_unlock(&s_lock);
    if (wake >= 0)
        close(wake);
    return Error_EMFILE;
}

int32_t SystemNative_XsdkCloseSocketEventPort(int32_t port)
{
    pthread_mutex_lock(&s_lock);
    Port* open = OpenPort(port);
    int wake = -1;
    if (open != NULL)
    {
        wake = open->wake;
        free(open->watches);
        memset(open, 0, sizeof(*open));
    }
    pthread_mutex_unlock(&s_lock);
    if (wake >= 0)
        close(wake);
    return open != NULL ? Error_SUCCESS : Error_EBADF;
}

int32_t SystemNative_XsdkChangeSocketEventRegistration(int32_t port, int32_t socket, int32_t events, uintptr_t data)
{
    int32_t result = Error_SUCCESS;
    int32_t interest = events & (SocketEvents_SA_READ | SocketEvents_SA_WRITE);
    pthread_mutex_lock(&s_lock);
    Port* open = OpenPort(port);
    Watch* watch = open != NULL ? FindWatch(open, socket) : NULL;
    if (open == NULL)
    {
        result = Error_EBADF;
    }
    else if (interest == 0)
    {
        if (watch != NULL)
            RemoveWatch(open, watch);
    }
    else
    {
        if (watch == NULL)
        {
            if (open->count == open->capacity)
            {
                int capacity = open->capacity ? open->capacity * 2 : 16;
                Watch* watches = (Watch*)realloc(open->watches, (size_t)capacity * sizeof(Watch));
                if (watches == NULL)
                {
                    pthread_mutex_unlock(&s_lock);
                    return Error_ENOMEM;
                }
                open->watches = watches;
                open->capacity = capacity;
            }
            watch = &open->watches[open->count++];
        }
        watch->fd = socket;
        watch->data = data;
        watch->interest = interest;
        watch->armed = interest;
        WakePort(open);
    }
    pthread_mutex_unlock(&s_lock);
    return result;
}

// When XAM's select refuses a set, it doesn't say which socket it objected to, and xsdk can only report the error
// as EIO. The cause isn't known; it might be a socket another thread closed after the set was built. Each socket is
// then asked on its own, without waiting. One that is refused is reported as failed, and the managed engine passes
// that to whatever is waiting on it.
static int PollEachAlone(struct pollfd* polled, int count)
{
    static bool logged;
    if (!logged)
    {
        logged = true;
        fprintf(stderr, "System.Native (xsdk): a poll of %d sockets failed (errno %d); asking each alone\n", count, errno);
    }
    int ready = 0;
    for (int i = 0; i < count; i++)
    {
        if (poll(&polled[i], 1, 0) < 0)
            polled[i].revents = POLLERR;
        ready += polled[i].revents != 0;
    }
    return ready;
}

// One slice's poll. A set holds PollGroupSockets at most (xsdk's poll fails with more), so a larger one is asked a
// group at a time without waiting, then waits out the slice if none was ready. The same applies after a refused set,
// so neither case keeps the thread busy.
static int PollSlice(struct pollfd* polled, int count)
{
    int ready;
    if (count <= PollGroupSockets)
    {
        ready = poll(polled, (nfds_t)count, PollSliceMilliseconds);
        if (ready >= 0 || errno == EINTR)
            return ready;
        ready = PollEachAlone(polled, count);
    }
    else
    {
        ready = 0;
        for (int first = 0; first < count; first += PollGroupSockets)
        {
            int size = count - first < PollGroupSockets ? count - first : PollGroupSockets;
            int group = poll(&polled[first], (nfds_t)size, 0);
            ready += group >= 0 ? group : PollEachAlone(&polled[first], size);
        }
    }
    if (ready == 0)
        poll(NULL, 0, PollSliceMilliseconds); // with no sockets, xsdk's poll sleeps
    return ready;
}

int32_t SystemNative_XsdkWaitForSocketEvents(int32_t port, SocketEvent* buffer, int32_t* count)
{
    struct pollfd* polled = NULL;
    int capacity = 0;
    for (;;)
    {
        int watched = 0;
        pthread_mutex_lock(&s_lock);
        Port* open = OpenPort(port);
        if (open == NULL)
        {
            pthread_mutex_unlock(&s_lock);
            free(polled);
            return Error_EBADF;
        }
        if (open->count + 1 > capacity)
        {
            capacity = open->count + 1;
            struct pollfd* grown = (struct pollfd*)realloc(polled, (size_t)capacity * sizeof(struct pollfd));
            if (grown == NULL)
            {
                pthread_mutex_unlock(&s_lock);
                free(polled);
                return Error_ENOMEM;
            }
            polled = grown;
        }
        for (int i = 0; i < open->count; i++)
        {
            const Watch* watch = &open->watches[i];
            if (watch->armed == 0)
                continue;
            polled[watched].fd = watch->fd;
            polled[watched].events = (short)(((watch->armed & SocketEvents_SA_READ) ? POLLIN : 0) |
                                             ((watch->armed & SocketEvents_SA_WRITE) ? POLLOUT : 0));
            polled[watched].revents = 0;
            watched++;
        }
        int wake = open->wake;
        int sockets = watched;
        if (wake >= 0)
        {
            polled[watched].fd = wake;
            polled[watched].events = POLLIN;
            polled[watched].revents = 0;
            watched++;
        }
        // From here a socket watched again sends the wake (WakePort): it can't be missed between this set and the poll.
        open->polling = true;
        pthread_mutex_unlock(&s_lock);

        int ready = PollSlice(polled, watched);

        pthread_mutex_lock(&s_lock);
        open = OpenPort(port);
        bool woken = false;
        if (open != NULL)
        {
            open->polling = false;
            woken = open->wakeSent;
            open->wakeSent = false;
        }
        pthread_mutex_unlock(&s_lock);
        if (wake >= 0 && (polled[sockets].revents & (POLLERR | POLLHUP | POLLNVAL)))
        {
            // The wake socket failed: drop it, and poll in slices from now on.
            ready--;
            pthread_mutex_lock(&s_lock);
            open = OpenPort(port);
            if (open != NULL && open->wake == wake)
                open->wake = -1;
            pthread_mutex_unlock(&s_lock);
            fprintf(stderr, "System.Native (xsdk): the event port's wake socket failed; polling in slices\n");
            close(wake);
        }
        else if (wake >= 0 && (woken || (polled[sockets].revents & POLLIN)))
        {
            // Read after wakeSent is cleared: a wake sent meanwhile, for a socket the next set takes in anyway, is
            // read here or wakes the next poll at once.
            DrainWake(wake);
            ready -= (polled[sockets].revents != 0);
        }
        if (ready <= 0)
            continue;
        watched = sockets;

        int32_t reported = 0;
        pthread_mutex_lock(&s_lock);
        open = OpenPort(port);
        for (int i = 0; open != NULL && i < watched && reported < *count; i++)
        {
            short revents = polled[i].revents;
            Watch* watch = revents != 0 ? FindWatch(open, polled[i].fd) : NULL;
            if (watch == NULL)
                continue;
            if (revents & POLLNVAL)
            {
                // Closed without SystemNative_XsdkForgetSocket.
                RemoveWatch(open, watch);
                continue;
            }
            int32_t events = ((revents & POLLIN) ? SocketEvents_SA_READ : 0) |
                             ((revents & POLLOUT) ? SocketEvents_SA_WRITE : 0);
            events &= watch->armed;
            if (revents & (POLLERR | POLLHUP))
            {
                // The managed engine treats an error as both directions being ready.
                events |= (revents & POLLERR) ? SocketEvents_SA_ERROR : SocketEvents_SA_CLOSE;
                watch->armed = 0;
            }
            else
            {
                watch->armed &= ~events;
            }
            if (events == 0)
                continue;
            memset(&buffer[reported], 0, sizeof(SocketEvent));
            buffer[reported].Data = watch->data;
            buffer[reported].Events = events;
            reported++;
        }
        pthread_mutex_unlock(&s_lock);
        if (open == NULL)
        {
            free(polled);
            return Error_EBADF;
        }
        if (reported > 0)
        {
            free(polled);
            *count = reported;
            return Error_SUCCESS;
        }
    }
}

void SystemNative_XsdkForgetSocket(int fd)
{
    pthread_mutex_lock(&s_lock);
    for (int i = 0; i < MaxPorts; i++)
    {
        Watch* watch = s_ports[i].open ? FindWatch(&s_ports[i], fd) : NULL;
        if (watch != NULL)
            RemoveWatch(&s_ports[i], watch);
    }
    pthread_mutex_unlock(&s_lock);
}

int SystemNative_XsdkSocket(int domain, int type, int protocol)
{
    if (domain != AF_INET)
    {
        errno = EAFNOSUPPORT;
        return -1;
    }
    return socket(domain, type, protocol);
}

ssize_t SystemNative_XsdkSend(int fd, const void* buffer, size_t length, int flags)
{
    ssize_t sent = send(fd, buffer, length, flags);
    WatchAgainIfBlocked(fd, sent < 0, SocketEvents_SA_WRITE);
    return sent;
}

ssize_t SystemNative_XsdkReceive(int fd, void* buffer, size_t length, int flags)
{
    ssize_t received = recv(fd, buffer, length, flags);
    WatchAgainIfBlocked(fd, received < 0, SocketEvents_SA_READ);
    return received;
}

ssize_t SystemNative_XsdkSendTo(
    int fd, const void* buffer, size_t length, int flags, const struct sockaddr* to, socklen_t toLength)
{
    ssize_t sent = sendto(fd, buffer, length, flags, to, toLength);
    WatchAgainIfBlocked(fd, sent < 0, SocketEvents_SA_WRITE);
    return sent;
}

ssize_t SystemNative_XsdkReceiveFrom(
    int fd, void* buffer, size_t length, int flags, struct sockaddr* from, socklen_t* fromLength)
{
    ssize_t received = recvfrom(fd, buffer, length, flags, from, fromLength);
    WatchAgainIfBlocked(fd, received < 0, SocketEvents_SA_READ);
    return received;
}

int SystemNative_XsdkAccept(int fd, struct sockaddr* address, socklen_t* length)
{
    int accepted = accept(fd, address, length);
    WatchAgainIfBlocked(fd, accepted < 0, SocketEvents_SA_READ);
    return accepted;
}

int SystemNative_XsdkConnect(int fd, const struct sockaddr* address, socklen_t length)
{
    int result = connect(fd, address, length);
    WatchAgainIfBlocked(fd, result < 0, SocketEvents_SA_WRITE);
    return result;
}

static size_t TotalLength(const struct msghdr* message)
{
    size_t total = 0;
    for (size_t i = 0; i < message->msg_iovlen; i++)
        total += message->msg_iov[i].iov_len;
    return total;
}

// One send of all the message's buffers: gathered into one when there are several.
ssize_t SystemNative_XsdkSendMessage(int fd, const struct msghdr* message, int flags)
{
    size_t total = TotalLength(message);
    const void* data = message->msg_iovlen == 1 ? message->msg_iov[0].iov_base : NULL;
    void* gathered = NULL;
    if (message->msg_iovlen > 1 && total > 0)
    {
        if ((gathered = malloc(total)) == NULL)
        {
            errno = ENOMEM;
            return -1;
        }
        size_t offset = 0;
        for (size_t i = 0; i < message->msg_iovlen; i++)
        {
            memcpy((char*)gathered + offset, message->msg_iov[i].iov_base, message->msg_iov[i].iov_len);
            offset += message->msg_iov[i].iov_len;
        }
        data = gathered;
    }
    ssize_t sent = message->msg_name != NULL
        ? SystemNative_XsdkSendTo(fd, data, total, flags, (const struct sockaddr*)message->msg_name, message->msg_namelen)
        : SystemNative_XsdkSend(fd, data, total, flags);
    int error = errno;
    free(gathered);
    errno = error;
    return sent;
}

// One receive into all the message's buffers: scattered from one when there are several. No control messages.
ssize_t SystemNative_XsdkReceiveMessage(int fd, struct msghdr* message, int flags)
{
    size_t total = TotalLength(message);
    void* data = message->msg_iovlen == 1 ? message->msg_iov[0].iov_base : NULL;
    void* scattered = NULL;
    if (message->msg_iovlen > 1 && total > 0)
    {
        if ((scattered = malloc(total)) == NULL)
        {
            errno = ENOMEM;
            return -1;
        }
        data = scattered;
    }
    ssize_t received = message->msg_name != NULL
        ? SystemNative_XsdkReceiveFrom(fd, data, total, flags, (struct sockaddr*)message->msg_name, &message->msg_namelen)
        : SystemNative_XsdkReceive(fd, data, total, flags);
    int error = errno;
    if (received > 0 && scattered != NULL)
    {
        size_t offset = 0;
        for (size_t i = 0; i < message->msg_iovlen && offset < (size_t)received; i++)
        {
            size_t part = message->msg_iov[i].iov_len;
            if (part > (size_t)received - offset)
                part = (size_t)received - offset;
            memcpy(message->msg_iov[i].iov_base, (char*)scattered + offset, part);
            offset += part;
        }
    }
    free(scattered);
    message->msg_controllen = 0;
    message->msg_flags = 0;
    errno = error;
    return received;
}

int SystemNative_XsdkIoctl(int fd, unsigned long request, void* argument)
{
    if (request == SIOCATMARK)
    {
        *(int*)argument = 0;
        return 0;
    }
    if (request != FIONREAD)
    {
        errno = ENOTTY;
        return -1;
    }
    // What a receive would take now: nothing unless the socket is readable, else what a peek gets (up to PeekBytes).
    struct pollfd readable = {.fd = fd, .events = POLLIN};
    int ready = poll(&readable, 1, 0);
    if (ready < 0)
        return -1;
    if (ready == 0 || !(readable.revents & POLLIN))
    {
        *(int*)argument = 0;
        return 0;
    }
    char* peeked = (char*)malloc(PeekBytes);
    if (peeked == NULL)
    {
        errno = ENOMEM;
        return -1;
    }
    ssize_t available = recv(fd, peeked, PeekBytes, MSG_PEEK);
    int error = errno;
    free(peeked);
    if (available < 0)
    {
        errno = error;
        return -1;
    }
    *(int*)argument = (int)available;
    return 0;
}

int SystemNative_XsdkGetHostName(char* name, size_t length)
{
    static const char HostName[] = "xbox360";
    if (length < sizeof(HostName))
    {
        errno = ENAMETOOLONG;
        return -1;
    }
    memcpy(name, HostName, sizeof(HostName));
    return 0;
}
