#include "msquic.h"
#include "../RelaxDesk.Native/quic_reliable_stream.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <vector>

#define RD_EXPORT extern "C" __attribute__((visibility("default")))

namespace {
constexpr char Protocol[] = "relaxdesk-video-datagram-v2";
constexpr uint16_t Capacity = 1200;
constexpr size_t QueueSize = 256;
struct Packet {
    uint16_t length{};
    std::array<uint8_t, Capacity> bytes{};
};
struct PendingSend {
    Packet data;
    QUIC_BUFFER buffer{};
};
struct Endpoint {
    const QUIC_API_TABLE* api{};
    HQUIC registration{}, configuration{}, connection{};
    std::vector<uint8_t> expectedDer;
    std::mutex gate;
    bool pinned{}, connected{}, failed{};
    uint32_t failureStatus{};
    bool hasFailureStatus{};
    uint16_t budget{};
    std::array<Packet, QueueSize> queue{};
    size_t index{}, size{};
    uint64_t receivedDatagrams{}, queueDrops{};
    std::atomic<size_t> pending{};
    std::atomic<bool> stopped{};
    std::mutex sendPoolMutex;
    std::array<PendingSend, QueueSize> sendStorage{};
    std::array<PendingSend*, QueueSize> freeSendSlots{};
    size_t freeSendCount{};

    Endpoint() {
        for (size_t i = 0; i < QueueSize; ++i) freeSendSlots[i] = &sendStorage[i];
        freeSendCount = QueueSize;
    }

    PendingSend* AcquireSendBuffer() {
        std::lock_guard lock(sendPoolMutex);
        if (freeSendCount == 0) return nullptr;
        return freeSendSlots[--freeSendCount];
    }

    void ReleaseSendBuffer(PendingSend* packet) {
        std::lock_guard lock(sendPoolMutex);
        freeSendSlots[freeSendCount++] = packet;
    }

    ~Endpoint() {
        if (!api) return;
        if (connection) api->ConnectionClose(connection);
        if (configuration) api->ConfigurationClose(configuration);
        if (registration) api->RegistrationClose(registration);
        MsQuicClose(api);
    }
};

QUIC_STATUS QUIC_API OnConnection(HQUIC, void* context, QUIC_CONNECTION_EVENT* event) {
    auto& endpoint = *static_cast<Endpoint*>(context);
    if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_SEND_STATE_CHANGED) {
        if (QUIC_DATAGRAM_SEND_STATE_IS_FINAL(event->DATAGRAM_SEND_STATE_CHANGED.State)) {
            endpoint.ReleaseSendBuffer(static_cast<PendingSend*>(event->DATAGRAM_SEND_STATE_CHANGED.ClientContext));
            --endpoint.pending;
        }
        return QUIC_STATUS_SUCCESS;
    }

    std::lock_guard lock(endpoint.gate);
    switch (event->Type) {
    case QUIC_CONNECTION_EVENT_PEER_CERTIFICATE_RECEIVED: {
        auto* certificate = reinterpret_cast<const QUIC_BUFFER*>(event->PEER_CERTIFICATE_RECEIVED.Certificate);
        endpoint.pinned = certificate && certificate->Length == endpoint.expectedDer.size() &&
            std::memcmp(certificate->Buffer, endpoint.expectedDer.data(), certificate->Length) == 0;
        if (!endpoint.pinned) {
            endpoint.failed = true;
            return QUIC_STATUS_BAD_CERTIFICATE;
        }
        break;
    }
    case QUIC_CONNECTION_EVENT_CONNECTED:
        endpoint.connected = endpoint.pinned;
        endpoint.failed = !endpoint.pinned;
        break;
    case QUIC_CONNECTION_EVENT_DATAGRAM_STATE_CHANGED:
        endpoint.budget = event->DATAGRAM_STATE_CHANGED.SendEnabled
            ? std::min(Capacity, event->DATAGRAM_STATE_CHANGED.MaxSendLength) : 0;
        break;
    case QUIC_CONNECTION_EVENT_DATAGRAM_RECEIVED: {
        auto* received = event->DATAGRAM_RECEIVED.Buffer;
        if (!endpoint.connected || !received->Length || received->Length > Capacity) break;
        ++endpoint.receivedDatagrams;
        if (endpoint.size == QueueSize) {
            endpoint.index = (endpoint.index + 1) % QueueSize;
            --endpoint.size;
            ++endpoint.queueDrops;
        }
        auto& slot = endpoint.queue[(endpoint.index + endpoint.size++) % QueueSize];
        slot.length = static_cast<uint16_t>(received->Length);
        std::memcpy(slot.bytes.data(), received->Buffer, slot.length);
        break;
    }
    case QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_TRANSPORT:
        endpoint.hasFailureStatus = true;
        endpoint.failureStatus = static_cast<uint32_t>(event->SHUTDOWN_INITIATED_BY_TRANSPORT.Status);
        [[fallthrough]];
    case QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_PEER:
    case QUIC_CONNECTION_EVENT_SHUTDOWN_COMPLETE:
        endpoint.stopped = true;
        endpoint.failed = true;
        break;
    default: break;
    }
    return QUIC_STATUS_SUCCESS;
}
}

RD_EXPORT int rd_mobile_quic_abi() { return 4; }

RD_EXPORT int rd_mobile_quic_failure_status(Endpoint* endpoint, uint32_t* status) {
    if (!endpoint || !status) return 0;
    std::lock_guard lock(endpoint->gate);
    if (!endpoint->hasFailureStatus) return 0;
    *status = endpoint->failureStatus;
    return 1;
}

struct MobilePathStatistics {
    uint32_t rtt, variation;
    uint64_t received, reordered, queueDrops, sent, suspectedLost, spuriousLost;
};

RD_EXPORT int rd_mobile_quic_statistics(Endpoint* endpoint, MobilePathStatistics* output) {
    if (!endpoint || !output) return -1;
    uint64_t drops{};
    {
        std::lock_guard lock(endpoint->gate);
        if (!endpoint->connected || endpoint->failed || !endpoint->receivedDatagrams || endpoint->stopped) return 0;
        drops = endpoint->queueDrops;
    }
    QUIC_STATISTICS_V2 statistics{};
    uint32_t size = sizeof(statistics);
    if (QUIC_FAILED(endpoint->api->GetParam(endpoint->connection, QUIC_PARAM_CONN_STATISTICS_V2, &size, &statistics)) ||
        size < QUIC_STATISTICS_V2_SIZE_1 || !statistics.Rtt) return 0;
    uint32_t variation = size >= QUIC_STATISTICS_V2_SIZE_4 ? statistics.RttVariance : UINT32_MAX;
    *output = {statistics.Rtt, variation, statistics.RecvTotalPackets, statistics.RecvReorderedPackets,
        drops, statistics.SendTotalPackets, statistics.SendSuspectedLostPackets, statistics.SendSpuriousLostPackets};
    return 1;
}

static int openEndpoint(const char* address, uint16_t port, const uint8_t* der, uint32_t length, Endpoint** output, bool relay) {
    if (!output) return -1;
    *output = nullptr;
    if (!address || !port || !der || length == 0 || length > 16384) return -1;
    QUIC_ADDR remote{};
    if (!QuicAddrFromString(address, port, &remote)) return -1;
    try {
        auto endpoint = std::make_unique<Endpoint>();
        endpoint->expectedDer.assign(der, der + length);
        if (QUIC_FAILED(MsQuicOpen2(&endpoint->api))) return -2;
        if (QUIC_FAILED(endpoint->api->RegistrationOpen(nullptr, &endpoint->registration))) return -3;
        QUIC_SETTINGS settings{};
        if (relay) {
            settings.IsSet.MinimumMtu = settings.IsSet.MaximumMtu = 1;
            settings.MinimumMtu = settings.MaximumMtu = 1260;
        }
        settings.IsSet.DatagramReceiveEnabled = 1;
        settings.DatagramReceiveEnabled = 1;
        settings.IsSet.IdleTimeoutMs = 1;
        settings.IdleTimeoutMs = 12000;
        settings.IsSet.KeepAliveIntervalMs = 1;
        settings.KeepAliveIntervalMs = 1500;
        settings.IsSet.StreamRecvWindowDefault = 1;
        settings.StreamRecvWindowDefault = 512 * 1024;
        settings.IsSet.SendBufferingEnabled = 1;
        settings.SendBufferingEnabled = 0;
        QUIC_BUFFER alpn{sizeof(Protocol) - 1, reinterpret_cast<uint8_t*>(const_cast<char*>(Protocol))};
        if (QUIC_FAILED(endpoint->api->ConfigurationOpen(endpoint->registration, &alpn, 1,
            &settings, sizeof(settings), nullptr, &endpoint->configuration))) return -4;
        QUIC_CREDENTIAL_CONFIG credentials{};
        credentials.Type = QUIC_CREDENTIAL_TYPE_NONE;
        // The certificate callback must accept the exact certificate from the existing
        // Host TLS channel. System PKI cannot validate a RelaxDesk private Host certificate.
        credentials.Flags = QUIC_CREDENTIAL_FLAG_CLIENT | QUIC_CREDENTIAL_FLAG_NO_CERTIFICATE_VALIDATION |
            QUIC_CREDENTIAL_FLAG_INDICATE_CERTIFICATE_RECEIVED | QUIC_CREDENTIAL_FLAG_USE_PORTABLE_CERTIFICATES;
        if (QUIC_FAILED(endpoint->api->ConfigurationLoadCredential(endpoint->configuration, &credentials))) return -5;
        if (QUIC_FAILED(endpoint->api->ConnectionOpen(endpoint->registration, OnConnection, endpoint.get(), &endpoint->connection))) return -6;
        if (QUIC_FAILED(endpoint->api->ConnectionStart(endpoint->connection, endpoint->configuration,
            QuicAddrGetFamily(&remote), address, port))) return -7;
        *output = endpoint.release();
        return 0;
    } catch (const std::bad_alloc&) { return -1; }
}

RD_EXPORT int rd_mobile_quic_open(const char* address, uint16_t port, const uint8_t* der, uint32_t length, Endpoint** output) {
    return openEndpoint(address, port, der, length, output, false);
}

RD_EXPORT int rd_mobile_quic_open_relay(uint16_t port, const uint8_t* der, uint32_t length, Endpoint** output) {
    return openEndpoint("127.0.0.1", port, der, length, output, true);
}

RD_EXPORT int rd_mobile_quic_budget(Endpoint* endpoint) {
    std::lock_guard lock(endpoint->gate);
    if (endpoint->failed) return -1;
    return endpoint->connected ? endpoint->budget : 0;
}

RD_EXPORT int rd_mobile_quic_send(Endpoint* endpoint, const uint8_t* bytes, uint16_t length) {
    int budget = rd_mobile_quic_budget(endpoint);
    if (!length || budget < 0 || length > Capacity) return -1;
    if (budget == 0) return 0;
    if (length > budget) return -1;
    if (endpoint->pending.fetch_add(1) >= QueueSize) {
        --endpoint->pending;
        return 0;
    }
    auto* packet = endpoint->AcquireSendBuffer();
    if (!packet) { --endpoint->pending; return 0; }
    std::memcpy(packet->data.bytes.data(), bytes, length);
    packet->buffer = {length, packet->data.bytes.data()};
    if (QUIC_SUCCEEDED(endpoint->api->DatagramSend(endpoint->connection, &packet->buffer, 1, QUIC_SEND_FLAG_NONE, packet)))
        return 1;
    endpoint->ReleaseSendBuffer(packet);
    --endpoint->pending;
    return -1;
}

RD_EXPORT int rd_mobile_quic_receive(Endpoint* endpoint, uint8_t* bytes, uint16_t capacity) {
    std::lock_guard lock(endpoint->gate);
    if (endpoint->failed) return -1;
    if (!endpoint->size) return 0;
    auto& packet = endpoint->queue[endpoint->index];
    if (packet.length > capacity) return -1;
    std::memcpy(bytes, packet.bytes.data(), packet.length);
    endpoint->index = (endpoint->index + 1) % QueueSize;
    --endpoint->size;
    return packet.length;
}

RD_EXPORT void rd_mobile_quic_close(Endpoint* endpoint) { delete endpoint; }


RD_EXPORT void rd_mobile_quic_stop(Endpoint* endpoint) {
    endpoint->stopped = true;
    {
        std::lock_guard lock(endpoint->gate);
        endpoint->failed = true;
    }
    endpoint->api->ConnectionShutdown(endpoint->connection, QUIC_CONNECTION_SHUTDOWN_FLAG_NONE, 0);
}

RD_EXPORT int rd_mobile_quic_stream_open(Endpoint* endpoint, rd::ReliableStream** output) {
    *output = nullptr;
    {
        std::lock_guard lock(endpoint->gate);
        if (endpoint->failed || !endpoint->connected) return -1;
    }
    auto stream = std::unique_ptr<rd::ReliableStream>(new (std::nothrow) rd::ReliableStream(endpoint->api, &endpoint->stopped));
    if (!stream) return -1;
    const auto* api = endpoint->api;
    if (QUIC_FAILED(api->StreamOpen(endpoint->connection, QUIC_STREAM_OPEN_FLAG_NONE,
        rd::ReliableStream::Callback, stream.get(), &stream->handle))) return -1;
    if (QUIC_FAILED(api->StreamStart(stream->handle, QUIC_STREAM_START_FLAG_IMMEDIATE))) return -1;
    *output = stream.release();
    return 0;
}

RD_EXPORT int rd_mobile_quic_stream_read(rd::ReliableStream* stream, uint8_t* data, uint32_t capacity) {
    return stream->Read(data, capacity);
}

RD_EXPORT int rd_mobile_quic_stream_write(rd::ReliableStream* stream, const uint8_t* data, uint32_t length) {
    return stream->Write(data, length);
}

RD_EXPORT int rd_mobile_quic_stream_wait(rd::ReliableStream* stream, int writable,
    rd::ReliableStream::ReadyCallback callback, void* context) {
    return stream ? stream->Wait(writable != 0, callback, context) : -1;
}

RD_EXPORT int rd_mobile_quic_stream_set_priority(rd::ReliableStream* stream, uint16_t priority) {
    if (QUIC_FAILED(stream->api->SetParam(stream->handle, QUIC_PARAM_STREAM_PRIORITY, sizeof(priority), &priority))) return -1;
    if (priority == UINT16_MAX) stream->SetSendWindow(4); // QuicAttachment.ControlPriority
    return 0;
}

RD_EXPORT void rd_mobile_quic_stream_close(rd::ReliableStream* stream) { delete stream; }
