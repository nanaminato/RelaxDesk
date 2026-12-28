// Linked only into the test copy of juice-static. No addresses or SDP in output.
#include "agent.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#define CHECK(x) do { if (!(x)) { fprintf(stderr, "failed line %d\n", __LINE__); exit(1); } } while (0)
typedef struct { char checks[40]; int count; volatile LONG received, inbound4, inbound6; } trace_t;

void trace_check(juice_agent_t *a, int family) {
    trace_t *t = a->config.user_ptr;
    if (t->count < 39) t->checks[t->count++] = family == AF_INET ? '4' : '6';
}

void trace_inbound(juice_agent_t *a, const addr_record_t *src) {
    trace_t *trace = a->config.user_ptr;
    addr_record_t peer = *src;
    addr_unmap_inet6_v4mapped((struct sockaddr *)&peer.addr, &peer.len);
    InterlockedIncrement(peer.addr.ss_family == AF_INET ? &trace->inbound4 : &trace->inbound6);
}

static void receive(juice_agent_t *a, const char *data, size_t length, void *p) {
    if (length == 8 && !memcmp(data, "rd-media", 8))
        InterlockedIncrement(&((trace_t *)p)->received);
}

static int run(int pref, int flip, int reverse, int blocked, int trickle) {
    juice_agent_t *agents[2];
    trace_t traces[2] = {0};
    char descriptions[2][1024], extra[2][256];
    for (int i = 0; i < 2; ++i) {
        juice_config_t config = {0};
        config.cb_recv = receive;
        config.user_ptr = traces + i;
        juice_agent_t *a = agents[i] = juice_create(&config);
        CHECK(a);
#ifdef PATCHED
        CHECK(juice_set_address_preference(a, 5) == JUICE_ERR_INVALID);
        CHECK(!juice_set_address_preference(a, pref));
#endif
        CHECK(!juice_gather_candidates(a));
#ifdef PATCHED
        CHECK(juice_set_address_preference(a, 0) == JUICE_ERR_FAILED);
#endif
        conn_lock(a);
        a->mode = i == flip ? AGENT_MODE_CONTROLLING : AGENT_MODE_CONTROLLED;
        CHECK(a->local.candidates_count);
        if (pref >= 3)
            for (int j = 0; j < a->local.candidates_count; ++j)
                CHECK(a->local.candidates[j].resolved.addr.ss_family == (pref == 3 ? AF_INET : AF_INET6));
        int port = addr_get_port((struct sockaddr *)&a->local.candidates[0].resolved.addr);
        char lines[2][256];
        for (int j = 0; j < 2; ++j) {
            int v6 = j ^ reverse;
            int family = v6 ? AF_INET6 : AF_INET;
            unsigned priority = ice_compute_priority(ICE_CANDIDATE_TYPE_HOST,
                pref == 1 ? (v6 ? AF_INET : AF_INET6) : family, 1, 0, 0);
            snprintf(lines[j], sizeof(lines[j]), "a=candidate:%d 1 UDP %u %s %d typ host\r\n",
                     j+1, priority, v6 ? "::1" : "127.0.0.1", blocked == (v6 ? 6 : 4) ? 9 : port);
        }
        snprintf(descriptions[i], sizeof(descriptions[i]), "a=ice-ufrag:%s\r\na=ice-pwd:%s\r\n%s%s",
                 a->local.ice_ufrag, a->local.ice_pwd, lines[0], trickle ? "" : lines[1]);
        strcpy(extra[i], lines[1]);
        conn_unlock(a);
    }
    timestamp_t start = current_timestamp();
    for (int i = 0; i < 2; ++i)
        CHECK(!juice_set_remote_description(agents[i], descriptions[1-i]));
    if (pref >= 3) {
        const char *mapped = "a=candidate:3 1 UDP 1234 ::ffff:127.0.0.1 9 typ host";
        const char *v6 = "a=candidate:3 1 UDP 1234 ::1 9 typ host";
        CHECK(juice_add_remote_candidate(agents[0], pref == 3 ? v6 : mapped) == JUICE_ERR_IGNORED);
    }
    if (trickle)
        for (int i = 0; i < 2; ++i) CHECK(!juice_add_remote_candidate(agents[i], extra[1-i]));
    while (current_timestamp() - start < 3000 &&
           (juice_get_state(agents[0]) != JUICE_STATE_COMPLETED ||
            juice_get_state(agents[1]) != JUICE_STATE_COMPLETED)) Sleep(1);
    printf("pref=%d role=%d order=%d drop=%d refresh=%d ms=%d", pref, flip, reverse, blocked, trickle,
           (int)(current_timestamp() - start));
    int selected[2] = {0};
    for (int i = 0; i < 2; ++i) {
        juice_agent_t *a = agents[i];
        char line[256] = {0};
        if (juice_get_state(a) == JUICE_STATE_COMPLETED &&
            !juice_get_selected_candidates(a, NULL, 0, line, sizeof(line)))
            selected[i] = strstr(line, "::1") ? 6 : 4;
        conn_lock(a);
        printf(" %c=", 'A'+i);
        for (int j = 0; j < a->candidate_pairs_count; ++j) {
            ice_candidate_pair_t *p = a->ordered_pairs[j];
            printf("%d%s", p->remote->resolved.addr.ss_family == AF_INET ? 4 : 6,
                   p->state == ICE_CANDIDATE_PAIR_STATE_SUCCEEDED ? "+" : "-");
        }
        printf("/%s/%d", traces[i].checks, selected[i]);
        if (pref >= 3) {
            CHECK(!strchr(traces[i].checks, pref == 3 ? '6' : '4'));
            for (int j = 0; j < a->candidate_pairs_count; ++j)
                CHECK(a->ordered_pairs[j]->remote->resolved.addr.ss_family == (pref == 3 ? AF_INET : AF_INET6));
        }
        conn_unlock(a);
        if (selected[i]) CHECK(!juice_send(a, "rd-media", 8));
    }
    for (int j = 0; j < 200 && !(traces[0].received && traces[1].received); ++j) Sleep(1);
    for (int i = 0; i < 2; ++i) juice_destroy(agents[i]);
    int ok = selected[0] == selected[1] && traces[0].received && traces[1].received;
    printf(" media=%d\n", ok);
    return ok ? selected[0] : 0;
}

#ifdef PATCHED
static juice_agent_t *create_agent(trace_t *trace, int preference, int controlling, int *port,
                                   char *credentials, size_t capacity) {
    juice_config_t config = {0};
    config.cb_recv = receive;
    config.user_ptr = trace;
    juice_agent_t *a = juice_create(&config);
    CHECK(a && !juice_set_address_preference(a, preference) && !juice_gather_candidates(a));
    conn_lock(a);
    CHECK(a->local.candidates_count > 0);
    a->mode = controlling ? AGENT_MODE_CONTROLLING : AGENT_MODE_CONTROLLED;
    *port = addr_get_port((struct sockaddr *)&a->local.candidates[0].resolved.addr);
    snprintf(credentials, capacity, "a=ice-ufrag:%s\r\na=ice-pwd:%s\r\n", a->local.ice_ufrag, a->local.ice_pwd);
    conn_unlock(a);
    return a;
}

static void exchange_marker(juice_agent_t **a, trace_t *traces) {
    for (int i = 0; i < 2; ++i) CHECK(!juice_send(a[i], "rd-media", 8));
    for (int i = 0; i < 200 && !(traces[0].received && traces[1].received); ++i) Sleep(1);
    CHECK(traces[0].received && traces[1].received);
}

// Only B has an advertised remote candidate. A must learn B from an actual
// authenticated, unsolicited check, or discard it when its local policy forbids B.
static void inbound(int family, int forbidden) {
    trace_t traces[2] = {0};
    char sdp[2][1024];
    int ports[2];
    juice_agent_t *a[2];
    int pref = family == 4 ? JUICE_ADDRESS_PREFER_IPV4 : JUICE_ADDRESS_PREFER_IPV6;
    int strict = family == 4 ? JUICE_ADDRESS_IPV6_ONLY : JUICE_ADDRESS_IPV4_ONLY;
    for (int i = 0; i < 2; ++i) {
        a[i] = create_agent(traces+i, !i && forbidden ? strict : pref, 1, ports+i, sdp[i], sizeof(sdp[i]));
        conn_lock(a[i]);
        a[i]->ice_tiebreaker = i+1;
        conn_unlock(a[i]);
    }
    size_t n = strlen(sdp[0]);
    snprintf(sdp[0]+n, sizeof(sdp[0])-n, "a=candidate:1 1 UDP 2122260223 %s %d typ host\r\n",
             family == 4 ? "127.0.0.1" : "::1", ports[0]);
    CHECK(!juice_set_remote_description(a[0], sdp[1]));
    CHECK(!juice_set_remote_description(a[1], sdp[0]));
    timestamp_t start = current_timestamp();
    volatile LONG *received = family == 4 ? &traces[0].inbound4 : &traces[0].inbound6;
    while (current_timestamp() - start < 3000) {
        if (forbidden ? *received >= 2 :
            juice_get_state(a[0]) == JUICE_STATE_COMPLETED && juice_get_state(a[1]) == JUICE_STATE_COMPLETED) break;
        Sleep(1);
    }
    CHECK(*received > 0);
    char line[256] = {0};
    if (forbidden) {
        CHECK(juice_get_selected_candidates(a[0], NULL, 0, line, sizeof(line)) < 0);
        conn_lock(a[0]);
        CHECK(a[0]->remote.candidates_count == 0 && a[0]->candidate_pairs_count == 0);
        CHECK(!traces[0].count && !traces[0].received && a[0]->mode == AGENT_MODE_CONTROLLING);
        conn_unlock(a[0]);
        CHECK(juice_send(a[0], "rd-media", 8) < 0 && !traces[1].received);
    } else {
        for (int i = 0; i < 2; ++i) {
            CHECK(juice_get_state(a[i]) == JUICE_STATE_COMPLETED);
            CHECK(!juice_get_selected_candidates(a[i], NULL, 0, line, sizeof(line)));
            CHECK(strstr(line, i ? "typ host" : "typ prflx"));
            CHECK(strstr(line, family == 4 ? "127.0.0.1" : "::1"));
            conn_lock(a[i]);
            CHECK(a[i]->mode == (i ? AGENT_MODE_CONTROLLING : AGENT_MODE_CONTROLLED));
            if (!i) {
                ice_candidate_t *remote = a[i]->selected_pair->remote;
                CHECK(remote->priority == ice_compute_priority(ICE_CANDIDATE_TYPE_PEER_REFLEXIVE, AF_INET6,
                                                              1, 0, ICE_CANDIDATE_TRANSPORT_UDP));
            }
            conn_unlock(a[i]);
        }
        exchange_marker(a, traces);
    }
    printf("inbound=%d forbidden=%d received=%ld learned=%d role_switched=%d media=%d\n",
           family, forbidden, *received, !forbidden, !forbidden, !forbidden);
    for (int i = 0; i < 2; ++i) juice_destroy(a[i]);
}

// No remote credentials and no gathering, so these synthetic pairs cannot
// start a network check. Compare against the expected priorities independently.
static void synthetic(int pref) {
    juice_config_t config = {0};
    juice_agent_t *a = juice_create(&config);
    CHECK(a && !juice_set_address_preference(a, pref));
    const char *ips[] = {"192.0.2.1", "::ffff:192.0.2.1", "fd00::1", "64:ff9b::c000:201"};
    ice_candidate_t remote[4];
    int expected = 0;
    for (int i = 0; i < 4; ++i) {
        char sdp[256];
        snprintf(sdp, sizeof(sdp), "a=candidate:%d 1 UDP 1000000 %s 48210 typ host", i+1, ips[i]);
        CHECK(!ice_parse_candidate_sdp(sdp, &remote[i]));
        CHECK(!agent_add_candidate_pair(a, NULL, &remote[i]));
        int v4 = i < 2;
        if ((pref == JUICE_ADDRESS_IPV4_ONLY && !v4) || (pref == JUICE_ADDRESS_IPV6_ONLY && v4)) {
            CHECK(a->candidate_pairs_count == expected);
            continue;
        }
        ice_candidate_pair_t *pair = a->candidate_pairs + expected++;
        CHECK(a->candidate_pairs_count == expected && !pair->local && pair->remote == &remote[i]);
        uint64_t local_pref = (v4 == (pref == JUICE_ADDRESS_PREFER_IPV4)) ? 8191u : 4095u;
        uint64_t host = (126ull << 24) + (local_pref << 8) + 255;
        uint64_t base = (1000000ull << 32) + 2*host;
        a->mode = AGENT_MODE_CONTROLLING;
        agent_update_candidate_pairs(a);
        CHECK(pair->priority == base+1);
        a->mode = AGENT_MODE_CONTROLLED;
        agent_update_candidate_pairs(a);
        CHECK(pair->priority == base && pair->remote->priority == 1000000);
        a->selected_pair = pair;
        char selected[256] = {0};
        CHECK(!juice_get_selected_candidates(a, NULL, 0, selected, sizeof(selected)));
        CHECK(strstr(selected, ips[i]));
        a->selected_pair = NULL;
    }
    CHECK(juice_set_address_preference(a, JUICE_ADDRESS_DEFAULT) == JUICE_ERR_FAILED);
    printf("synthetic=%d pairs=%d priorities=ok local=absent remote=ok roles=2\n", pref, expected);
    juice_destroy(a);
}

static int succeeded(juice_agent_t *a, int family) {
    int result = 0;
    conn_lock(a);
    for (int i = 0; i < a->candidate_pairs_count; ++i) {
        ice_candidate_pair_t *pair = a->ordered_pairs[i];
        if (pair->remote->resolved.addr.ss_family == family &&
            pair->state == ICE_CANDIDATE_PAIR_STATE_SUCCEEDED)
            result = 1;
    }
    conn_unlock(a);
    return result;
}

// Delay only preferred-family traffic with a loopback socket. First wait for
// both other-family checks. Then allow the controlled agent's preferred check
// to finish before delivering the controller's. No changes to agent timers,
// sorting, state or nomination. The wire USE-CANDIDATE is the observation point.
static void competing(int preferred, int controller, int reverse) {
    int family = preferred == 4 ? AF_INET : AF_INET6;
    int other = preferred == 4 ? AF_INET6 : AF_INET;
    trace_t traces[2] = {0};
    juice_agent_t *a[2];
    char descriptions[2][1024];
    int ports[2];
    for (int i = 0; i < 2; ++i)
        a[i] = create_agent(traces+i, preferred == 4 ? JUICE_ADDRESS_PREFER_IPV4 : JUICE_ADDRESS_PREFER_IPV6,
                            i == controller, ports+i, descriptions[i], sizeof(descriptions[i]));
    CHECK(ports[0] != ports[1]);
    SOCKET gate = socket(family, SOCK_DGRAM, IPPROTO_UDP);
    addr_record_t loop = {0};
    CHECK(gate != INVALID_SOCKET && addr_resolve(preferred == 4 ? "127.0.0.1" : "::1", "0", SOCK_DGRAM, &loop, 1) == 1);
    struct sockaddr *addr = (struct sockaddr *)&loop.addr;
    CHECK(bind(gate, addr, loop.len) == 0 && getsockname(gate, addr, &loop.len) == 0);
    unsigned long nonblocking = 1;
    CHECK(!ioctlsocket(gate, FIONBIO, &nonblocking));
    int gate_port = addr_get_port(addr);
    for (int i = 0; i < 2; ++i) {
        for (int j = 0; j < 2; ++j) {
            int version = (reverse ^ j) ? 6 : 4;
            unsigned priority = ice_compute_priority(ICE_CANDIDATE_TYPE_HOST,
                version == preferred ? AF_INET6 : AF_INET, 1, 0, ICE_CANDIDATE_TRANSPORT_UDP);
            size_t n = strlen(descriptions[i]);
            snprintf(descriptions[i]+n, sizeof(descriptions[i])-n, "a=candidate:%d 1 UDP %u %s %d typ host\r\n",
                j+1, priority, version == 4 ? "127.0.0.1" : "::1", version == preferred ? gate_port : ports[i]);
        }
    }
    timestamp_t start = current_timestamp();
    for (int i = 0; i < 2; ++i) CHECK(!juice_set_remote_description(a[i], descriptions[1-i]));
    int nominated = 0, sent = 0, deferred = 0;
    while (current_timestamp() - start < 3000 && !(traces[0].received && traces[1].received)) {
        if (!sent && juice_get_state(a[0]) == JUICE_STATE_COMPLETED && juice_get_state(a[1]) == JUICE_STATE_COMPLETED) {
            CHECK(nominated);
            for (int i = 0; i < 2; ++i) {
                char line[256] = {0};
                CHECK(!juice_get_selected_candidates(a[i], NULL, 0, line, sizeof(line)));
                CHECK(strstr(line, preferred == 4 ? "127.0.0.1" : "::1"));
                CHECK(!juice_send(a[i], "rd-media", 8));
            }
            sent = 1;
        }
        char data[2048];
        struct sockaddr_storage remote;
        socklen_t len = sizeof(remote);
        int n = recvfrom(gate, data, sizeof(data), 0, (struct sockaddr *)&remote, &len);
        if (n < 0) {
            CHECK(WSAGetLastError() == WSAEWOULDBLOCK);
            Sleep(1);
            continue;
        }
        int source = addr_get_port((struct sockaddr *)&remote);
        int side = source == ports[0] ? 0 : 1;
        if (ports[side] != source) continue;
        if (is_stun_datagram(data, n)) {
            stun_message_t msg;
            CHECK(stun_read(data, n, &msg) >= 0);
            if (msg.use_candidate && !nominated) {
                CHECK(side == controller);
                for (int i = 0; i < 2; ++i) CHECK(succeeded(a[i], family) && succeeded(a[i], other));
                nominated = 1;
            }
            if (msg.msg_class == STUN_CLASS_REQUEST && !nominated &&
                (!succeeded(a[0], other) || !succeeded(a[1], other) ||
                 (side == controller && !succeeded(a[1-side], family)))) {
                deferred++;
                continue; // leave retry pacing to libjuice
            }
        }
        addr_set_port(addr, ports[1-side]);
        CHECK(sendto(gate, data, n, 0, addr, loop.len) == n);
    }
    CHECK(sent && nominated && traces[0].received && traces[1].received);
    printf("dual=%d controller=%d order=%d deferred=%d both_succeeded=1 nominated=%d media=1 ms=%d\n",
           preferred, controller, reverse, deferred, preferred, (int)(current_timestamp()-start));
    closesocket(gate);
    for (int i = 0; i < 2; ++i) juice_destroy(a[i]);
}
#endif

int main(void) {
    juice_set_log_level(JUICE_LOG_LEVEL_NONE);
    int failures = 0;
#ifdef PATCHED
    CHECK(juice_set_address_preference(NULL, JUICE_ADDRESS_DEFAULT) == JUICE_ERR_INVALID);
    for (int pref = 0; pref <= 4; ++pref) synthetic(pref);
    for (int family = 4; family <= 6; family += 2) {
        inbound(family, 1);
        inbound(family, 0);
        for (int role = 0; role < 2; ++role)
            for (int order = 0; order < 2; ++order)
                competing(family, role, order);
    }
#endif
    for (int role = 0; role < 2; ++role)
        for (int reverse = 0; reverse < 2; ++reverse) {
            failures += run(0, role, reverse, 0, 0) != 6;
#ifdef PATCHED
            failures += run(3, role, reverse, 0, 0) != 4;
            failures += run(4, role, reverse, 0, 0) != 6;
            for (int p = 1; p <= 2; ++p) {
                int family = p == 1 ? 4 : 6;
                failures += run(p, role, reverse, 0, 0) != family;
                failures += run(p, role, reverse, family, 0) != 10-family;
                failures += run(p, role, reverse, 0, 1) == 0;
            }
#endif
        }
    return failures != 0;
}
