// Linked only into the test copy of juice-static. No addresses or SDP in output.
#include "agent.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#define CHECK(x) do { if (!(x)) { fprintf(stderr, "failed line %d\n", __LINE__); exit(1); } } while (0)
typedef struct { char checks[40]; int count; volatile LONG received; } trace_t;

void trace_check(juice_agent_t *a, int family) {
    trace_t *t = a->config.user_ptr;
    if (t->count < 39) t->checks[t->count++] = family == AF_INET ? '4' : '6';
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

int main(void) {
    juice_set_log_level(JUICE_LOG_LEVEL_NONE);
    int failures = 0;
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
