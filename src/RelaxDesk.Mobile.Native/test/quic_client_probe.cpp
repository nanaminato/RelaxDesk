#include "msquic.h"
#include <array>
#include <chrono>
#include <cstring>
#include <fstream>
#include <iostream>
#include <iterator>
#include <new>
#include <thread>
#include <vector>

extern "C" {
struct MobilePathStatistics {
    uint32_t rtt, variation;
    uint64_t received, reordered, queueDrops, sent, suspectedLost, spuriousLost;
};
int rd_mobile_quic_open(const char*, uint16_t, const uint8_t*, uint32_t, void**);
int rd_mobile_quic_budget(void*);
int rd_mobile_quic_statistics(void*, MobilePathStatistics*);
int rd_mobile_quic_send(void*, const uint8_t*, uint16_t);
int rd_mobile_quic_receive(void*, uint8_t*, uint16_t);
void rd_mobile_quic_close(void*);
void rd_mobile_quic_stop(void*);
int rd_mobile_quic_stream_open(void*, void**);
int rd_mobile_quic_stream_read(void*, uint8_t*, uint32_t);
int rd_mobile_quic_stream_write(void*, const uint8_t*, uint32_t);
int rd_mobile_quic_stream_set_priority(void*, uint16_t);
void rd_mobile_quic_stream_close(void*);
}
namespace {
constexpr char Protocol[] = "relaxdesk-video-datagram-v2";
uint8_t data[] = {15, 86, 31, 23};
QUIC_BUFFER echo{sizeof(data), data};

struct DatagramEcho {
    QUIC_BUFFER buffer{};
    std::array<uint8_t, 1200> data{};
};

struct Server {
    const QUIC_API_TABLE* api{};
    HQUIC registration{}, configuration{}, listener{};
    ~Server() {
        if (!api) return;
        if (listener) api->ListenerClose(listener);
        if (configuration) api->ConfigurationClose(configuration);
        if (registration) api->RegistrationClose(registration);
        MsQuicClose(api);
    }
};

QUIC_STATUS QUIC_API HandleStream(HQUIC stream, void* context, QUIC_STREAM_EVENT* event) {
    auto& server = *static_cast<Server*>(context);
    if (event->Type == QUIC_STREAM_EVENT_RECEIVE) {
        const auto& receive = event->RECEIVE;
        if (receive.AbsoluteOffset + receive.TotalBufferLength > sizeof(data)) return QUIC_STATUS_INVALID_PARAMETER;
        size_t position = static_cast<size_t>(receive.AbsoluteOffset);
        for (uint32_t i = 0; i < receive.BufferCount; ++i) {
            const auto& buffer = receive.Buffers[i];
            if (std::memcmp(data + position, buffer.Buffer, buffer.Length) != 0) return QUIC_STATUS_INVALID_PARAMETER;
            position += buffer.Length;
        }
        if (position == sizeof(data)) return server.api->StreamSend(stream, &echo, 1, QUIC_SEND_FLAG_FIN, nullptr);
    }
    if (event->Type == QUIC_STREAM_EVENT_SHUTDOWN_COMPLETE) server.api->StreamClose(stream);
    return QUIC_STATUS_SUCCESS;
}

QUIC_STATUS QUIC_API HandleConnection(HQUIC connection, void* context, QUIC_CONNECTION_EVENT* event) {
    auto& server = *static_cast<Server*>(context);
    if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_RECEIVED) {
        const auto* received = event->DATAGRAM_RECEIVED.Buffer;
        auto* response = new (std::nothrow) DatagramEcho;
        if (!response) return QUIC_STATUS_OUT_OF_MEMORY;
        if (received->Length > response->data.size()) { delete response; return QUIC_STATUS_INVALID_PARAMETER; }
        std::memcpy(response->data.data(), received->Buffer, received->Length);
        response->buffer = {received->Length, response->data.data()};
        if (QUIC_FAILED(server.api->DatagramSend(connection, &response->buffer, 1, QUIC_SEND_FLAG_NONE, response)))
            delete response;
    } else if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_SEND_STATE_CHANGED &&
        QUIC_DATAGRAM_SEND_STATE_IS_FINAL(event->DATAGRAM_SEND_STATE_CHANGED.State)) {
        delete static_cast<DatagramEcho*>(event->DATAGRAM_SEND_STATE_CHANGED.ClientContext);
    } else if (event->Type == QUIC_CONNECTION_EVENT_PEER_STREAM_STARTED) {
        server.api->SetCallbackHandler(event->PEER_STREAM_STARTED.Stream, reinterpret_cast<void*>(HandleStream), context);
    } else if (event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_COMPLETE) {
        server.api->ConnectionClose(connection);
    }
    return QUIC_STATUS_SUCCESS;
}

QUIC_STATUS QUIC_API Accept(HQUIC, void* context, QUIC_LISTENER_EVENT* event) {
    if (event->Type != QUIC_LISTENER_EVENT_NEW_CONNECTION) return QUIC_STATUS_SUCCESS;
    auto& server = *static_cast<Server*>(context);
    HQUIC peer = event->NEW_CONNECTION.Connection;
    server.api->SetCallbackHandler(peer, reinterpret_cast<void*>(HandleConnection), context);
    return server.api->ConnectionSetConfiguration(peer, server.configuration);
}

template <class Operation> int Poll(Operation operation) {
    for (int i = 0; i < 600; ++i) {
        int result = operation();
        if (result != 0) return result;
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    return 0;
}
}

int main(int argc, char** argv) {
    bool serve = argc == 4 && std::strcmp(argv[3], "--serve") == 0;
    if (argc != 4) return 2;
    Server server;
    QUIC_BUFFER alpn{sizeof(Protocol) - 1, reinterpret_cast<uint8_t*>(const_cast<char*>(Protocol))};
    QUIC_SETTINGS options{};
    options.IsSet.DatagramReceiveEnabled = 1;
    options.DatagramReceiveEnabled = 1;
    options.IsSet.PeerBidiStreamCount = 1;
    options.PeerBidiStreamCount = 2;
    QUIC_CERTIFICATE_FILE certificate{argv[2], argv[1]};
    QUIC_CREDENTIAL_CONFIG credentials{};
    credentials.Type = QUIC_CREDENTIAL_TYPE_CERTIFICATE_FILE;
    credentials.CertificateFile = &certificate;
    QUIC_ADDR address{};
    auto check = [](QUIC_STATUS result, const char* stage) {
        if (QUIC_SUCCEEDED(result)) return true;
        std::cerr << stage << " failed: " << result << '\n';
        return false;
    };
    if (!QuicAddrFromString("127.0.0.1", 0, &address) ||
        !check(MsQuicOpen2(&server.api), "open") ||
        !check(server.api->RegistrationOpen(nullptr, &server.registration), "register") ||
        !check(server.api->ConfigurationOpen(server.registration, &alpn, 1, &options, sizeof(options), nullptr, &server.configuration), "configure") ||
        !check(server.api->ConfigurationLoadCredential(server.configuration, &credentials), "load credentials") ||
        !check(server.api->ListenerOpen(server.registration, Accept, &server, &server.listener), "open listener") ||
        !check(server.api->ListenerStart(server.listener, &alpn, 1, &address), "start listener")) return 3;
    uint32_t size = sizeof(address);
    if (QUIC_FAILED(server.api->GetParam(server.listener, QUIC_PARAM_LISTENER_LOCAL_ADDRESS, &size, &address))) return 4;
    if (serve) {
        std::cout << QuicAddrGetPort(&address) << std::endl;
        std::string command;
        if (std::getline(std::cin, command) && (command == "CUT" || command == "BLACKHOLE")) {
            server.api->RegistrationShutdown(server.registration, command == "BLACKHOLE"
                ? QUIC_CONNECTION_SHUTDOWN_FLAG_SILENT : QUIC_CONNECTION_SHUTDOWN_FLAG_NONE, 0);
            std::getline(std::cin, command);
        }
        return 0;
    }
    std::ifstream file(argv[3], std::ios::binary);
    std::vector<uint8_t> pin((std::istreambuf_iterator<char>(file)), {});
    if (pin.empty()) return 5;
    void* client{};
    auto port = QuicAddrGetPort(&address);
    if (rd_mobile_quic_open("127.0.0.1", port, pin.data(), static_cast<uint32_t>(pin.size()), &client)) return 6;
    int budget = Poll([&] { return rd_mobile_quic_budget(client); });
    if (budget <= 0 || rd_mobile_quic_send(client, data, sizeof(data)) != 1) {
        rd_mobile_quic_close(client);
        return 7;
    }
    std::array<uint8_t, 1200> reply{};
    int length = Poll([&] { return rd_mobile_quic_receive(client, reply.data(), reply.size()); });
    if (length != sizeof(data) || std::memcmp(reply.data(), data, sizeof(data)) != 0) {
        rd_mobile_quic_close(client);
        return 8;
    }
    MobilePathStatistics statistics{};
    if (Poll([&] { return rd_mobile_quic_statistics(client, &statistics); }) != 1 ||
        !statistics.rtt || !statistics.received || !statistics.sent || statistics.queueDrops) {
        rd_mobile_quic_close(client);
        return 15;
    }
    void* stream{};
    if (rd_mobile_quic_stream_open(client, &stream) != 0) { rd_mobile_quic_close(client); return 11; }
    int written = rd_mobile_quic_stream_set_priority(stream, UINT16_MAX) == 0
        ? rd_mobile_quic_stream_write(stream, data, sizeof(data)) : -1;
    size_t received = 0;
    while (written == 1 && received < sizeof(data)) {
        int bytes = Poll([&] { return rd_mobile_quic_stream_read(stream, reply.data() + received, sizeof(data) - received); });
        if (bytes <= 0) break;
        received += static_cast<size_t>(bytes);
    }
    bool match = received == sizeof(data) && std::memcmp(reply.data(), data, sizeof(data)) == 0;
    int eof = Poll([&] { return rd_mobile_quic_stream_read(stream, reply.data(), reply.size()); });
    rd_mobile_quic_stream_close(stream);
    if (!match || eof != -2) { rd_mobile_quic_close(client); return 12; }
    if (rd_mobile_quic_stream_open(client, &stream) != 0) { rd_mobile_quic_close(client); return 13; }
    rd_mobile_quic_stop(client);
    int stopped = Poll([&] { return rd_mobile_quic_stream_read(stream, reply.data(), reply.size()); });
    rd_mobile_quic_stream_close(stream);
    int stoppedStatistics = rd_mobile_quic_statistics(client, &statistics);
    rd_mobile_quic_close(client);
    if (stopped != -1 || stoppedStatistics != 0) return 14;
    pin.back() ^= 0x01;
    if (rd_mobile_quic_open("127.0.0.1", port, pin.data(), static_cast<uint32_t>(pin.size()), &client)) return 9;
    int rejected = Poll([&] { return rd_mobile_quic_budget(client); });
    int rejectedStatistics = rd_mobile_quic_statistics(client, &statistics);
    rd_mobile_quic_close(client);
    if (rejected != -1 || rejectedStatistics != 0) return 10;
    std::cout << "PASS portable MsQuic DATAGRAM, RTT statistics, reliable stream roundtrip and shutdown; tampered Host certificate rejected\n";
}
