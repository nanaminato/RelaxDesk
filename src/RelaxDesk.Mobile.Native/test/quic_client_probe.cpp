#include "msquic.h"
#include <array>
#include <chrono>
#include <cstring>
#include <fstream>
#include <iostream>
#include <iterator>
#include <thread>
#include <vector>

extern "C" {
int rd_mobile_quic_open(const char*, uint16_t, const uint8_t*, uint32_t, void**);
int rd_mobile_quic_budget(void*);
int rd_mobile_quic_send(void*, const uint8_t*, uint16_t);
int rd_mobile_quic_receive(void*, uint8_t*, uint16_t);
void rd_mobile_quic_close(void*);
}
namespace {
constexpr char Protocol[] = "relaxdesk-video-datagram-v2";
uint8_t data[] = {15, 86, 31, 23};
QUIC_BUFFER echo{sizeof(data), data};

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

QUIC_STATUS QUIC_API HandleConnection(HQUIC connection, void* context, QUIC_CONNECTION_EVENT* event) {
    auto& server = *static_cast<Server*>(context);
    if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_RECEIVED) {
        const auto* received = event->DATAGRAM_RECEIVED.Buffer;
        if (received->Length == sizeof(data) && std::memcmp(data, received->Buffer, sizeof(data)) == 0)
            server.api->DatagramSend(connection, &echo, 1, QUIC_SEND_FLAG_NONE, nullptr);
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
    if (argc != 4) return 2;
    Server server;
    QUIC_BUFFER alpn{sizeof(Protocol) - 1, reinterpret_cast<uint8_t*>(const_cast<char*>(Protocol))};
    QUIC_SETTINGS options{};
    options.IsSet.DatagramReceiveEnabled = 1;
    options.DatagramReceiveEnabled = 1;
    QUIC_CERTIFICATE_FILE certificate{argv[1], argv[2]};
    QUIC_CREDENTIAL_CONFIG credentials{};
    credentials.Type = QUIC_CREDENTIAL_TYPE_CERTIFICATE_FILE;
    credentials.CertificateFile = &certificate;
    QUIC_ADDR address{};
    if (!QuicAddrFromString("127.0.0.1", 0, &address) ||
        QUIC_FAILED(MsQuicOpen2(&server.api)) ||
        QUIC_FAILED(server.api->RegistrationOpen(nullptr, &server.registration)) ||
        QUIC_FAILED(server.api->ConfigurationOpen(server.registration, &alpn, 1, &options, sizeof(options), nullptr, &server.configuration)) ||
        QUIC_FAILED(server.api->ConfigurationLoadCredential(server.configuration, &credentials)) ||
        QUIC_FAILED(server.api->ListenerOpen(server.registration, Accept, &server, &server.listener)) ||
        QUIC_FAILED(server.api->ListenerStart(server.listener, &alpn, 1, &address))) return 3;
    uint32_t size = sizeof(address);
    if (QUIC_FAILED(server.api->GetParam(server.listener, QUIC_PARAM_LISTENER_LOCAL_ADDRESS, &size, &address))) return 4;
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
    rd_mobile_quic_close(client);
    if (length != sizeof(data) || std::memcmp(reply.data(), data, sizeof(data)) != 0) return 8;
    pin.back() ^= 0x01;
    if (rd_mobile_quic_open("127.0.0.1", port, pin.data(), static_cast<uint32_t>(pin.size()), &client)) return 9;
    int rejected = Poll([&] { return rd_mobile_quic_budget(client); });
    rd_mobile_quic_close(client);
    if (rejected != -1) return 10;
    std::cout << "PASS portable MsQuic DATAGRAM roundtrip; tampered Host certificate rejected\n";
}
