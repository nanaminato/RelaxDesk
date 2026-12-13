#pragma once

#include <algorithm>
#include <atomic>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <vector>

namespace rd {
constexpr uint32_t StreamWriteLimit = 16 * 1024;

struct StreamSendBuffer {
    QUIC_BUFFER buffer{};
    uint8_t bytes[StreamWriteLimit];
};

struct ReliableStream {
    const QUIC_API_TABLE* api;
    HQUIC handle{};
    const std::atomic<bool>* ownerStopped;
    std::mutex gate;
    std::vector<QUIC_BUFFER> buffers;
    uint32_t count{}, index{}, offset{};
    uint64_t remaining{}, indicated{};
    bool eof{}, failed{};
    // Send buffering is disabled on Windows. A completion can therefore cost
    // an entire RTT. Keep file writes in flight without queueing control input.
    uint32_t sending{}, sendLimit{1};
    std::vector<std::unique_ptr<StreamSendBuffer>> freeBuffers;

    void EnableFileWindow() {
        std::lock_guard lock(gate);
        sendLimit = 32; // bounded by 32 * 16 KiB per file stream
        writeWaiter.Signal();
    }

    using ReadyCallback = void (*)(void*);
    struct Waiter {
        ReadyCallback callback{};
        void* context{};
        void Signal() {
            if (!callback) return;
            auto notify = callback;
            callback = nullptr;
            notify(context);
        }
    };
    Waiter readWaiter, writeWaiter;

    // Test readiness and arm the one-shot callback under the same mutex as
    // the events that change it. Removing a waiter also joins its callback.
    int Wait(bool writable, ReadyCallback callback, void* context) {
        std::lock_guard lock(gate);
        auto& waiter = writable ? writeWaiter : readWaiter;
        if (!callback) { waiter = {}; return 0; }
        if (failed || (ownerStopped && *ownerStopped) ||
            (writable ? sending < sendLimit : remaining != 0 || eof)) return 1;
        if (waiter.callback) return -1;
        waiter = {callback, context};
        return 0;
    }

    void SendCompleted(StreamSendBuffer* buffer) {
        std::unique_ptr<StreamSendBuffer> returned(buffer);
        std::lock_guard lock(gate);
        if (returned && freeBuffers.size() < sendLimit)
            freeBuffers.push_back(std::move(returned));
        --sending;
        writeWaiter.Signal();
    }

    explicit ReliableStream(const QUIC_API_TABLE* api, const std::atomic<bool>* ownerStopped = nullptr)
        : api(api), ownerStopped(ownerStopped) {}
    ~ReliableStream() { if (handle) api->StreamClose(handle); }

    static QUIC_STATUS QUIC_API Callback(HQUIC, void* context, QUIC_STREAM_EVENT* event) {
        auto& stream = *static_cast<ReliableStream*>(context);
        if (event->Type == QUIC_STREAM_EVENT_SEND_COMPLETE) {
            stream.SendCompleted(static_cast<StreamSendBuffer*>(event->SEND_COMPLETE.ClientContext));
            return QUIC_STATUS_SUCCESS;
        }
        std::lock_guard lock(stream.gate);
        switch (event->Type) {
        case QUIC_STREAM_EVENT_RECEIVE:
            if (event->RECEIVE.Flags & QUIC_RECEIVE_FLAG_FIN) stream.eof = true;
            if (!event->RECEIVE.TotalBufferLength) break;
            // Single receive indication: MsQuic owns these buffers until the
            // consumer has drained them and calls StreamReceiveComplete.
            try { stream.buffers.assign(event->RECEIVE.Buffers, event->RECEIVE.Buffers + event->RECEIVE.BufferCount); }
            catch (const std::bad_alloc&) {
                stream.failed = true;
                stream.readWaiter.Signal();
                stream.writeWaiter.Signal();
                return QUIC_STATUS_OUT_OF_MEMORY;
            }
            stream.count = event->RECEIVE.BufferCount;
            stream.index = stream.offset = 0;
            stream.remaining = stream.indicated = event->RECEIVE.TotalBufferLength;
            stream.readWaiter.Signal();
            return QUIC_STATUS_PENDING;
        case QUIC_STREAM_EVENT_PEER_SEND_SHUTDOWN:
            stream.eof = true;
            break;
        case QUIC_STREAM_EVENT_PEER_SEND_ABORTED:
        case QUIC_STREAM_EVENT_PEER_RECEIVE_ABORTED:
            stream.failed = true;
            break;
        case QUIC_STREAM_EVENT_SHUTDOWN_COMPLETE:
            if (event->SHUTDOWN_COMPLETE.ConnectionShutdown) stream.failed = true;
            break;
        default: break;
        }
        if (stream.failed || stream.eof) stream.readWaiter.Signal();
        if (stream.failed) stream.writeWaiter.Signal();
        return QUIC_STATUS_SUCCESS;
    }

    // Positive means bytes read; zero means pending; -1 failure; -2 EOF.
    int Read(uint8_t* output, uint32_t capacity) {
        if (ownerStopped && *ownerStopped) return -1;
        uint32_t written = 0;
        uint64_t complete = 0;
        {
            std::lock_guard lock(gate);
            if (failed) return -1;
            if (!remaining) return eof ? -2 : 0;
            while (index < count && written < capacity && remaining) {
                const auto& part = buffers[index];
                uint32_t amount = (std::min)(capacity - written, part.Length - offset);
                std::memcpy(output + written, part.Buffer + offset, amount);
                remaining -= amount;
                written += amount;
                offset += amount;
                if (offset == part.Length) { ++index; offset = 0; }
            }
            if (!remaining) { complete = indicated; buffers.clear(); }
        }
        if (complete) api->StreamReceiveComplete(handle, complete);
        return static_cast<int>(written);
    }

    int Write(const uint8_t* input, uint32_t length) {
        if ((ownerStopped && *ownerStopped) || !length || length > StreamWriteLimit) return -1;
        std::unique_ptr<StreamSendBuffer> send;
        {
            std::lock_guard lock(gate);
            if (failed) return -1;
            if (sending >= sendLimit) return 0;
            ++sending;
            if (!freeBuffers.empty()) {
                send = std::move(freeBuffers.back());
                freeBuffers.pop_back();
            }
        }
        if (!send) {
            send.reset(new (std::nothrow) StreamSendBuffer);
            if (!send) { SendCompleted(nullptr); return -1; }
        }
        std::memcpy(send->bytes, input, length);
        send->buffer = {length, send->bytes};
        auto* raw = send.release();
        if (QUIC_SUCCEEDED(api->StreamSend(handle, &raw->buffer, 1, QUIC_SEND_FLAG_NONE, raw))) return 1;
        SendCompleted(raw);
        return -1;
    }
};
}
