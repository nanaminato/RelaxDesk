#define QUIC_API_ENABLE_PREVIEW_FEATURES
#include "third_party/msquic/msquic.h"
#include <wincrypt.h>
#include <array>
#include <atomic>
#include <condition_variable>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include "quic_reliable_stream.h"

namespace {
constexpr char Protocol[] = "relaxdesk-video-datagram-v2";
constexpr uint16_t DatagramCap = 1200;
constexpr size_t QueueCap = 256;
constexpr HRESULT Retry = HRESULT_FROM_WIN32(ERROR_RETRY);
constexpr HRESULT Timeout = HRESULT_FROM_WIN32(ERROR_TIMEOUT);

struct Datagram {
    uint16_t length{};
    std::array<uint8_t, DatagramCap> bytes;
};

struct SendBuffer {
    Datagram data{};
    QUIC_BUFFER buffer{};
};

struct Endpoint {
    HMODULE module{};
    const QUIC_API_TABLE* api{};
    HQUIC registration{}, configuration{}, listener{};
    std::atomic<HQUIC> connection{};
    PCCERT_CONTEXT expected{};
    bool server{}, pinned{}, connected{};
    uint16_t sendBudget{};
    HRESULT failure{};
    std::atomic<bool> connectedAtomic{false};
    std::atomic<uint16_t> sendBudgetAtomic{0};
    std::atomic<HRESULT> failureAtomic{0};
    std::mutex mutex;
    std::condition_variable changed;
    std::array<Datagram, QueueCap> queue;
    size_t start{}, queued{};
    uint64_t queueDrops{}, receivedDatagrams{};
    std::atomic<unsigned> sending{};
    std::atomic<unsigned> videoSendLimit{QueueCap - 8};
    std::mutex sendPoolMutex;
    std::array<SendBuffer, QueueCap> sendStorage;
    std::array<SendBuffer*, QueueCap> freeSendSlots{};
    size_t freeSendCount{};
    bool acceptsStreams{};
    std::array<std::unique_ptr<rd::ReliableStream>, 8> incomingStreams{};
    rd::ReliableStream::Waiter recvWaiter{}; // protected by mutex
    rd::ReliableStream::Waiter sendWaiter{}; // protected by sendPoolMutex

    Endpoint() {
        for (size_t i = 0; i < QueueCap; ++i) freeSendSlots[i] = &sendStorage[i];
        freeSendCount = QueueCap;
    }

    int Wait(bool writable, rd::ReliableStream::ReadyCallback callback, void* context) {
        if (!writable) {
            std::lock_guard lock(mutex);
            if (!callback) { recvWaiter = {}; return 0; }
            if (queued > 0 || failure != 0) return 1;
            if (recvWaiter.callback) return -1;
            recvWaiter = {callback, context};
            return 0;
        }
        std::lock_guard lock(sendPoolMutex);
        if (!callback) { sendWaiter = {}; return 0; }
        if (failureAtomic.load(std::memory_order_acquire) != 0) return 1;
        const bool ready = connectedAtomic.load(std::memory_order_acquire) &&
            sendBudgetAtomic.load(std::memory_order_acquire) > 0;
        const unsigned limit = videoSendLimit.load(std::memory_order_relaxed);
        if (ready && freeSendCount > 0 && sending.load(std::memory_order_acquire) < limit) return 1;
        if (sendWaiter.callback) return -1;
        sendWaiter = {callback, context};
        return 0;
    }

    void SignalSendWaiter() {
        std::lock_guard lock(sendPoolMutex);
        sendWaiter.Signal();
    }

    SendBuffer* AcquireSendBuffer() {
        std::lock_guard lock(sendPoolMutex);
        if (freeSendCount == 0) return nullptr;
        return freeSendSlots[--freeSendCount];
    }

    void ReleaseSendBuffer(SendBuffer* packet) {
        std::lock_guard lock(sendPoolMutex);
        freeSendSlots[freeSendCount++] = packet;
    }

    ~Endpoint() {
        if (api) {
            decltype(incomingStreams) pending;
            {
                std::lock_guard lock(mutex);
                acceptsStreams = false;
                pending = std::move(incomingStreams);
            }
            for (auto& stream : pending) stream.reset();
            if (listener) api->ListenerClose(listener);
            if (auto peer = connection.load()) api->ConnectionClose(peer);
            if (configuration) api->ConfigurationClose(configuration);
            if (registration) api->RegistrationClose(registration);
            auto close = reinterpret_cast<decltype(&MsQuicClose)>(GetProcAddress(module, "MsQuicClose"));
            close(api);
        }
        if (expected) CertFreeCertificateContext(expected);
        if (module) FreeLibrary(module);
    }
};

QUIC_STATUS QUIC_API onConnection(HQUIC, void* context, QUIC_CONNECTION_EVENT* event) {
    auto& self = *static_cast<Endpoint*>(context);
    if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_SEND_STATE_CHANGED) {
        auto& send = event->DATAGRAM_SEND_STATE_CHANGED;
        if (QUIC_DATAGRAM_SEND_STATE_IS_FINAL(send.State)) {
            auto* packet = static_cast<SendBuffer*>(send.ClientContext);
            std::lock_guard lock(self.sendPoolMutex);
            self.freeSendSlots[self.freeSendCount++] = packet;
            const unsigned inFlight = self.sending.fetch_sub(1, std::memory_order_acq_rel) - 1;
            if (inFlight < self.videoSendLimit.load(std::memory_order_relaxed) || self.freeSendCount == 1)
                self.sendWaiter.Signal();
        }
        return QUIC_STATUS_SUCCESS;
    }

    bool notify = false;
    bool signalSend = false;
    {
        std::lock_guard lock(self.mutex);
        switch (event->Type) {
        case QUIC_CONNECTION_EVENT_PEER_CERTIFICATE_RECEIVED: {
            auto cert = reinterpret_cast<const QUIC_BUFFER*>(event->PEER_CERTIFICATE_RECEIVED.Certificate);
            if (!self.expected || !cert || cert->Length != self.expected->cbCertEncoded ||
                std::memcmp(cert->Buffer, self.expected->pbCertEncoded, cert->Length) != 0) {
                self.failure = QUIC_STATUS_BAD_CERTIFICATE;
                self.failureAtomic.store(self.failure, std::memory_order_release);
                self.recvWaiter.Signal();
                signalSend = true;
                notify = true;
                break;
            }
            self.pinned = true;
            notify = true;
            break;
        }
        case QUIC_CONNECTION_EVENT_CONNECTED:
            self.connected = self.server || self.pinned;
            self.connectedAtomic.store(self.connected, std::memory_order_release);
            if (self.connected && self.sendBudget > 0) signalSend = true;
            notify = true;
            break;
        case QUIC_CONNECTION_EVENT_DATAGRAM_STATE_CHANGED:
            self.sendBudget = event->DATAGRAM_STATE_CHANGED.SendEnabled ? event->DATAGRAM_STATE_CHANGED.MaxSendLength : 0;
            self.sendBudgetAtomic.store(self.sendBudget, std::memory_order_release);
            if (self.connected && self.sendBudget > 0) signalSend = true;
            notify = true;
            break;
        case QUIC_CONNECTION_EVENT_DATAGRAM_RECEIVED: {
            auto datagram = event->DATAGRAM_RECEIVED.Buffer;
            if (!self.connected || datagram->Length == 0 || datagram->Length > DatagramCap) break;
            ++self.receivedDatagrams;
            if (self.queued == QueueCap) {
                ++self.queueDrops;
                self.start = (self.start + 1) % QueueCap;
                --self.queued;
            }
            auto& slot = self.queue[(self.start + self.queued++) % QueueCap];
            slot.length = static_cast<uint16_t>(datagram->Length);
            std::memcpy(slot.bytes.data(), datagram->Buffer, slot.length);
            self.recvWaiter.Signal();
            notify = true;
            break;
        }
        case QUIC_CONNECTION_EVENT_PEER_STREAM_STARTED: {
            auto& peer = event->PEER_STREAM_STARTED;
            for (auto& pending : self.incomingStreams) {
                if (!self.acceptsStreams || !self.connected || (peer.Flags & QUIC_STREAM_OPEN_FLAG_UNIDIRECTIONAL)) break;
                if (pending) continue;
                pending.reset(new (std::nothrow) rd::ReliableStream(self.api));
                if (!pending) break;
                pending->handle = peer.Stream;
                self.api->SetCallbackHandler(peer.Stream, reinterpret_cast<void*>(rd::ReliableStream::Callback), pending.get());
                return QUIC_STATUS_SUCCESS;
            }
            return QUIC_STATUS_ABORTED;
        }
        case QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_TRANSPORT:
            if (!self.failure) {
                self.failure = event->SHUTDOWN_INITIATED_BY_TRANSPORT.Status;
                self.failureAtomic.store(self.failure, std::memory_order_release);
            }
            self.recvWaiter.Signal();
            signalSend = true;
            notify = true;
            break;
        case QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_PEER:
        case QUIC_CONNECTION_EVENT_SHUTDOWN_COMPLETE:
            if (!self.failure) {
                self.failure = HRESULT_FROM_WIN32(ERROR_CONNECTION_ABORTED);
                self.failureAtomic.store(self.failure, std::memory_order_release);
            }
            self.recvWaiter.Signal();
            signalSend = true;
            notify = true;
            break;
        default: break;
        }
    }
    if (signalSend) self.SignalSendWaiter();
    if (notify) self.changed.notify_all();
    if (event->Type == QUIC_CONNECTION_EVENT_PEER_CERTIFICATE_RECEIVED &&
        self.failureAtomic.load(std::memory_order_acquire) == QUIC_STATUS_BAD_CERTIFICATE)
        return QUIC_STATUS_BAD_CERTIFICATE;
    return QUIC_STATUS_SUCCESS;
}

QUIC_STATUS QUIC_API onListener(HQUIC, void* context, QUIC_LISTENER_EVENT* event) {
    if (event->Type != QUIC_LISTENER_EVENT_NEW_CONNECTION) return QUIC_STATUS_SUCCESS;
    auto& self = *static_cast<Endpoint*>(context);
    HQUIC connection = event->NEW_CONNECTION.Connection;
    HQUIC empty{};
    if (!self.connection.compare_exchange_strong(empty, connection)) return QUIC_STATUS_CONNECTION_REFUSED;
    self.api->SetCallbackHandler(connection, reinterpret_cast<void*>(onConnection), context);
    QUIC_STATUS status = self.api->ConnectionSetConfiguration(connection, self.configuration);
    if (QUIC_FAILED(status)) self.connection.store(nullptr);
    return status;
}

HRESULT loadApi(Endpoint& self, const wchar_t* dll) {
    self.module = LoadLibraryExW(dll, nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!self.module) return HRESULT_FROM_WIN32(GetLastError());
    auto open = reinterpret_cast<decltype(&MsQuicOpenVersion)>(GetProcAddress(self.module, "MsQuicOpenVersion"));
    if (!open || !GetProcAddress(self.module, "MsQuicClose")) return HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);
    return open(QUIC_API_VERSION_2, reinterpret_cast<const void**>(&self.api));
}

HRESULT configure(Endpoint& self, const wchar_t* dll, PCCERT_CONTEXT certificate, QUIC_BUFFER& alpn,
    QUIC_CERTIFICATE_PKCS12* serverPfx, bool relay) {
    HRESULT result = loadApi(self, dll);
    if (FAILED(result)) return result;
    result = self.api->RegistrationOpen(nullptr, &self.registration);
    if (FAILED(result)) return result;
    QUIC_SETTINGS settings{};
    if (relay) {
        // Both inner legs use IPv4 loopback. Limit the outer UDP payload to 1232
        // even if the outer route uses IPv6 with a 1280-byte MTU.
        settings.IsSet.MinimumMtu = settings.IsSet.MaximumMtu = TRUE;
        settings.MinimumMtu = settings.MaximumMtu = 1260;
    }
    settings.IsSet.DatagramReceiveEnabled = TRUE;
    settings.DatagramReceiveEnabled = TRUE;
    settings.IsSet.IdleTimeoutMs = TRUE;
    settings.IdleTimeoutMs = 12000;
    settings.IsSet.KeepAliveIntervalMs = TRUE;
    settings.KeepAliveIntervalMs = 1500;
    settings.IsSet.StreamRecvWindowDefault = TRUE;
    settings.StreamRecvWindowDefault = 512 * 1024;
    settings.IsSet.SendBufferingEnabled = TRUE;
    settings.SendBufferingEnabled = FALSE;
    // Sender-only opt-in. Do not change the congestion policy for a viewer's uploads.
    wchar_t policy[4]{};
    if (self.server && GetEnvironmentVariableW(L"RELAXDESK_QUIC_VIDEO_CC", policy, 4) == 3 &&
        wcscmp(policy, L"bbr") == 0) {
        settings.IsSet.CongestionControlAlgorithm = TRUE;
        settings.CongestionControlAlgorithm = QUIC_CONGESTION_CONTROL_ALGORITHM_BBR;
    }
    result = self.api->ConfigurationOpen(self.registration, &alpn, 1, &settings, sizeof(settings), nullptr, &self.configuration);
    if (settings.IsSet.CongestionControlAlgorithm &&
        (result == QUIC_STATUS_NOT_SUPPORTED || result == QUIC_STATUS_INVALID_PARAMETER)) {
        // Older MsQuic runtimes can reject the optional algorithm.
        settings.IsSet.CongestionControlAlgorithm = FALSE;
        settings.CongestionControlAlgorithm = 0;
        result = self.api->ConfigurationOpen(self.registration, &alpn, 1, &settings, sizeof(settings), nullptr, &self.configuration);
    }
    if (FAILED(result)) return result;
    QUIC_CREDENTIAL_CONFIG credentials{};
    if (self.server && serverPfx) {
        credentials.Type = QUIC_CREDENTIAL_TYPE_CERTIFICATE_PKCS12;
        credentials.CertificatePkcs12 = serverPfx;
    } else if (self.server) {
        credentials.Type = QUIC_CREDENTIAL_TYPE_CERTIFICATE_CONTEXT;
        credentials.CertificateContext = const_cast<CERT_CONTEXT*>(certificate);
    } else {
        self.expected = CertDuplicateCertificateContext(certificate);
        if (!self.expected) return E_OUTOFMEMORY;
        credentials.Type = QUIC_CREDENTIAL_TYPE_NONE;
        credentials.Flags = QUIC_CREDENTIAL_FLAG_CLIENT | QUIC_CREDENTIAL_FLAG_NO_CERTIFICATE_VALIDATION |
            QUIC_CREDENTIAL_FLAG_INDICATE_CERTIFICATE_RECEIVED | QUIC_CREDENTIAL_FLAG_USE_PORTABLE_CERTIFICATES;
    }
    return self.api->ConfigurationLoadCredential(self.configuration, &credentials);
}
}

extern "C" __declspec(dllexport) HRESULT rd_quic_tls_provider(const wchar_t* runtimeDll, uint32_t* output) {
    if (!runtimeDll || !output) return E_INVALIDARG;
    Endpoint probe;
    HRESULT result = loadApi(probe, runtimeDll);
    if (FAILED(result)) return result;
    QUIC_TLS_PROVIDER provider{};
    uint32_t size = sizeof(provider);
    result = probe.api->GetParam(nullptr, QUIC_PARAM_GLOBAL_TLS_PROVIDER, &size, &provider);
    if (FAILED(result)) return result;
    if (size != sizeof(provider)) return E_UNEXPECTED;
    *output = static_cast<uint32_t>(provider);
    return S_OK;
}

static HRESULT openEndpoint(const wchar_t* runtimeDll, PCCERT_CONTEXT certificate,
    const char* address, uint16_t* port, int server, Endpoint** output, QUIC_CERTIFICATE_PKCS12* serverPfx, bool relay = false) {
    if (!runtimeDll || !certificate || !address || !port || !output || (!server && !*port)) return E_INVALIDARG;
    *output = nullptr;
    QUIC_ADDR local{};
    if (InetPtonA(AF_INET, address, &local.Ipv4.sin_addr) == 1)
        local.Ipv4.sin_family = AF_INET;
    else if (InetPtonA(AF_INET6, address, &local.Ipv6.sin6_addr) == 1)
        local.Ipv6.sin6_family = AF_INET6;
    else
        return E_INVALIDARG;
    QuicAddrSetPort(&local, *port);
    auto self = std::unique_ptr<Endpoint>(new (std::nothrow) Endpoint);
    if (!self) return E_OUTOFMEMORY;
    self->server = server != 0;
    QUIC_BUFFER alpn{ sizeof(Protocol) - 1, reinterpret_cast<uint8_t*>(const_cast<char*>(Protocol)) };
    HRESULT result = configure(*self, runtimeDll, certificate, alpn, serverPfx, relay);
    if (FAILED(result)) return result;
    if (self->server) {
        result = self->api->ListenerOpen(self->registration, onListener, self.get(), &self->listener);
        if (FAILED(result)) return result;
        result = self->api->ListenerStart(self->listener, &alpn, 1, &local);
        if (FAILED(result)) return result;
        uint32_t size = sizeof(local);
        result = self->api->GetParam(self->listener, QUIC_PARAM_LISTENER_LOCAL_ADDRESS, &size, &local);
        if (FAILED(result)) return result;
        *port = QuicAddrGetPort(&local);
    } else {
        HQUIC connection{};
        result = self->api->ConnectionOpen(self->registration, onConnection, self.get(), &connection);
        if (FAILED(result)) return result;
        self->connection.store(connection);
        result = self->api->ConnectionStart(connection, self->configuration, QuicAddrGetFamily(&local), address, *port);
        if (FAILED(result)) return result;
    }
    *output = self.release();
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT rd_quic_open(const wchar_t* runtimeDll, PCCERT_CONTEXT certificate,
    const char* address, uint16_t* port, int server, Endpoint** output) {
    return openEndpoint(runtimeDll, certificate, address, port, server, output, nullptr);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_open_relay(const wchar_t* runtimeDll, PCCERT_CONTEXT certificate,
    uint16_t* port, int server, Endpoint** output) {
    return openEndpoint(runtimeDll, certificate, "127.0.0.1", port, server, output, nullptr, true);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_open_relay_pfx(const wchar_t* runtimeDll, PCCERT_CONTEXT certificate,
    uint16_t* port, const uint8_t* pfx, uint32_t length, const char* password, Endpoint** output) {
    if (output) *output = nullptr;
    if (!pfx || !length || length > 65536 || !password) return E_INVALIDARG;
    QUIC_CERTIFICATE_PKCS12 credentials{pfx, length, password};
    return openEndpoint(runtimeDll, certificate, "127.0.0.1", port, 1, output, &credentials, true);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_open_pfx(const wchar_t* runtimeDll, PCCERT_CONTEXT certificate,
    const char* address, uint16_t* port, const uint8_t* pfx, uint32_t length, const char* password, Endpoint** output) {
    if (output) *output = nullptr;
    if (!pfx || !length || length > 65536 || !password) return E_INVALIDARG;
    QUIC_CERTIFICATE_PKCS12 credentials{pfx, length, password};
    return openEndpoint(runtimeDll, certificate, address, port, 1, output, &credentials);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_ready(Endpoint* self, uint16_t* budget) {
    if (!self || !budget) return E_INVALIDARG;
    HRESULT failure = self->failureAtomic.load(std::memory_order_acquire);
    if (failure) return failure;
    uint16_t maxSend = self->sendBudgetAtomic.load(std::memory_order_acquire);
    if (!self->connectedAtomic.load(std::memory_order_acquire) || maxSend == 0) return Retry;
    *budget = (std::min)(maxSend, DatagramCap);
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT rd_quic_send(Endpoint* self, const uint8_t* data, uint16_t length) {
    if (!data || !length || length > DatagramCap) return E_INVALIDARG;
    uint16_t budget{};
    HRESULT status = rd_quic_ready(self, &budget);
    if (FAILED(status)) return status;
    if (length > budget) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    // RDB1 is the system audio datagram type. Reserve room for short audio packets
    // when video is producing a burst of fragments on the same connection.
    const bool audio = length >= 32 && std::memcmp(data, "RDB1", 4) == 0;
    const size_t limit = audio ? QueueCap : self->videoSendLimit.load(std::memory_order_relaxed);
    if (self->sending.fetch_add(1) >= limit) {
        --self->sending;
        return Retry;
    }
    auto* packet = self->AcquireSendBuffer();
    if (!packet) { --self->sending; return Retry; }
    std::memcpy(packet->data.bytes.data(), data, length);
    packet->buffer = { length, packet->data.bytes.data() };
    const auto flags = audio ? QUIC_SEND_FLAG_DGRAM_PRIORITY : QUIC_SEND_FLAG_NONE;
    status = self->api->DatagramSend(self->connection.load(), &packet->buffer, 1, flags, packet);
    if (FAILED(status)) {
        self->ReleaseSendBuffer(packet);
        --self->sending;
    }
    return status;
}

extern "C" __declspec(dllexport) HRESULT rd_quic_video_send_limit(Endpoint* self, unsigned limit) {
    if (limit < 8 || limit > QueueCap - 8) return E_INVALIDARG;
    self->videoSendLimit.store(limit, std::memory_order_relaxed);
    std::lock_guard lock(self->sendPoolMutex);
    if (self->freeSendCount > 0 && self->sending.load(std::memory_order_acquire) < limit)
        self->sendWaiter.Signal();
    return S_OK;
}

extern "C" __declspec(dllexport) int rd_quic_wait(Endpoint* self, int writable,
    rd::ReliableStream::ReadyCallback callback, void* context) {
    return self ? self->Wait(writable != 0, callback, context) : -1;
}

extern "C" __declspec(dllexport) HRESULT rd_quic_receive(Endpoint* self, uint8_t* data, uint16_t capacity,
    uint16_t* length, uint32_t milliseconds) {
    if (!self || !data || !length || milliseconds > 1000) return E_INVALIDARG;
    std::unique_lock lock(self->mutex);
    if (!self->changed.wait_for(lock, std::chrono::milliseconds(milliseconds),
        [&] { return self->queued || self->failure; })) return Timeout;
    if (self->failure) return self->failure;
    auto& slot = self->queue[self->start];
    if (capacity < slot.length) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    *length = slot.length;
    std::memcpy(data, slot.bytes.data(), slot.length);
    self->start = (self->start + 1) % QueueCap;
    --self->queued;
    return S_OK;
}

struct PathStatistics {
    uint32_t rtt, variation;
    uint64_t received, reordered, queueDrops, sent, suspectedLost, spuriousLost;
};

extern "C" __declspec(dllexport) HRESULT rd_quic_statistics_v2(Endpoint* self, PathStatistics* output) {
    if (!self || !output) return E_INVALIDARG;
    uint64_t drops{};
    {
        std::lock_guard lock(self->mutex);
        if (!self->connected || self->failure || !self->receivedDatagrams) return S_FALSE;
        drops = self->queueDrops;
    }
    QUIC_STATISTICS_V2 stats{};
    uint32_t size = sizeof(stats);
    if (FAILED(self->api->GetParam(self->connection.load(), QUIC_PARAM_CONN_STATISTICS_V2, &size, &stats)) ||
        size < QUIC_STATISTICS_V2_SIZE_1) return S_FALSE;
    uint32_t variation = size >= QUIC_STATISTICS_V2_SIZE_4 ? stats.RttVariance : UINT32_MAX;
    *output = { stats.Rtt, variation, stats.RecvTotalPackets, stats.RecvReorderedPackets, drops, stats.SendTotalPackets, stats.SendSuspectedLostPackets, stats.SendSpuriousLostPackets };
    return S_OK;
}

extern "C" __declspec(dllexport) void rd_quic_close(Endpoint* self) { delete self; }

extern "C" __declspec(dllexport) void rd_quic_stop(Endpoint* self) {
    if (auto connection = self->connection.load())
        self->api->ConnectionShutdown(connection, QUIC_CONNECTION_SHUTDOWN_FLAG_NONE, 0);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_send_dscp(Endpoint* self, uint8_t requested, uint8_t* effective) {
    auto connection = self->connection.load();
    if (!connection) return E_FAIL;
    if (requested > 63) return E_INVALIDARG;
    const auto status = self->api->SetParam(connection, QUIC_PARAM_CONN_SEND_DSCP, sizeof(requested), &requested);
    if (QUIC_FAILED(status)) return status;
    uint32_t length = sizeof(*effective);
    return self->api->GetParam(connection, QUIC_PARAM_CONN_SEND_DSCP, &length, effective);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_congestion_settings(Endpoint* self,
    uint16_t* algorithm, uint32_t* initialWindowPackets, uint8_t* pacing) {
    auto connection = self->connection.load();
    if (!connection) return E_FAIL;
    QUIC_SETTINGS settings{};
    uint32_t length = sizeof(settings);
    const auto status = self->api->GetParam(connection, QUIC_PARAM_CONN_SETTINGS, &length, &settings);
    if (QUIC_FAILED(status)) return status;
    *algorithm = settings.CongestionControlAlgorithm;
    *initialWindowPackets = settings.InitialWindowPackets;
    *pacing = settings.PacingEnabled;
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT rd_quic_enable_streams(Endpoint* self) {
    HQUIC connection;
    {
        std::lock_guard lock(self->mutex);
        if (!self->connected || self->failure || !(connection = self->connection.load())) return E_FAIL;
        self->acceptsStreams = true;
    }
    QUIC_SETTINGS settings{};
    settings.IsSet.PeerBidiStreamCount = TRUE;
    settings.PeerBidiStreamCount = static_cast<uint16_t>(self->incomingStreams.size());
    return self->api->SetParam(connection, QUIC_PARAM_CONN_SETTINGS, sizeof(settings), &settings);
}

extern "C" __declspec(dllexport) HRESULT rd_quic_stream_accept(Endpoint* self, rd::ReliableStream** result) {
    *result = nullptr;
    std::lock_guard lock(self->mutex);
    if (self->failure) return self->failure;
    for (auto& pending : self->incomingStreams)
        if (pending) { *result = pending.release(); return S_OK; }
    return Retry;
}

extern "C" __declspec(dllexport) HRESULT rd_quic_stream_open(Endpoint* self, rd::ReliableStream** result) {
    *result = nullptr;
    HQUIC connection;
    {
        std::lock_guard lock(self->mutex);
        if (!self->connected || self->failure || !(connection = self->connection.load())) return E_FAIL;
    }
    auto stream = std::unique_ptr<rd::ReliableStream>(new (std::nothrow) rd::ReliableStream(self->api));
    if (!stream) return E_OUTOFMEMORY;
    auto status = self->api->StreamOpen(connection, QUIC_STREAM_OPEN_FLAG_NONE, rd::ReliableStream::Callback, stream.get(), &stream->handle);
    if (QUIC_FAILED(status)) return status;
    status = self->api->StreamStart(stream->handle, QUIC_STREAM_START_FLAG_IMMEDIATE);
    if (QUIC_FAILED(status)) return status;
    *result = stream.release();
    return S_OK;
}

extern "C" __declspec(dllexport) int rd_quic_stream_read(rd::ReliableStream* stream, uint8_t* data, uint32_t capacity) {
    return stream->Read(data, capacity);
}

extern "C" __declspec(dllexport) int rd_quic_stream_write(rd::ReliableStream* stream, const uint8_t* data, uint32_t length) {
    return stream->Write(data, length);
}

extern "C" __declspec(dllexport) int rd_quic_stream_wait(rd::ReliableStream* stream, int writable,
    rd::ReliableStream::ReadyCallback callback, void* context) {
    return stream ? stream->Wait(writable != 0, callback, context) : -1;
}

extern "C" __declspec(dllexport) int rd_quic_stream_set_priority(rd::ReliableStream* stream, uint16_t priority) {
    if (QUIC_FAILED(stream->api->SetParam(stream->handle, QUIC_PARAM_STREAM_PRIORITY, sizeof(priority), &priority))) return -1;
    if (priority == 0) stream->SetSendWindow(32); // QuicAttachment.FilePriority
    if (priority == UINT16_MAX) stream->SetSendWindow(4); // QuicAttachment.ControlPriority
    return 0;
}

extern "C" __declspec(dllexport) void rd_quic_stream_close(rd::ReliableStream* stream) { delete stream; }
