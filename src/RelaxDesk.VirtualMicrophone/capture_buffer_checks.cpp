#include "producer_control.h"
#include "capture_position.h"

#include <array>
#include <algorithm>
#include <cstdio>
#include <fstream>

using namespace relaxdesk::microphone;

int main(int argc, char** argv)
{
    capture_buffer buffer;
    constexpr logon_scope owner{2, 1234}, other_logon{2, 1235}, other_session{3, 1234};
    constexpr uint64_t now = 10'000'000;
    std::array<int16_t, capture_buffer::samples_per_frame> input{}, output{};
    int checks = 0;
    auto check = [&](bool pass) { ++checks; if (!pass) std::fprintf(stderr, "failed capture buffer check %d\n", checks); return pass; };
    capture_position position;
    position.reset(now);
    position.advance(now + 100, 960, 48000, 2);
    if (!check(position.offset() == 0)) return 1;
    if (!check(position.ticks_until_next_packet(480, 48000) == 99'900)) return 1;
    if (!check(capture_position::first_readable_packet(1920, 960, 1920) == 0) ||
        !check(capture_position::first_readable_packet(1921, 960, 1920) == 1) ||
        !check(capture_position::first_readable_packet(2880, 960, 1920) == 1) ||
        !check(capture_position::first_readable_packet(2881, 960, 1920) == 2)) return 1;
    if (!check(capture_position::packet_at_or_after(0, 960) == 0) ||
        !check(capture_position::packet_at_or_after(959, 960) == 1) ||
        !check(capture_position::packet_at_or_after(960, 960) == 1) ||
        !check(capture_position::packet_at_or_after(961, 960) == 2)) return 1;
    position.advance(now + 209, 960, 48000, 2);
    if (!check(position.offset() == 2)) return 1;
    position.advance(now + 200'000, 960, 48000, 2);
    if (!check(position.offset() == 0)) return 1;
    if (!check(position.ticks_until_next_packet(480, 48000) == 100'000)) return 1;
    position.resume(now + 1'000'000);
    position.advance(now + 1'100'000, 960, 48000, 2);
    if (!check(position.offset() == 960)) return 1;
    position.advance(now, 960, 48000, 2);
    if (!check(position.offset() == 960)) return 1;
    position.reset(now);
    if (!check(position.offset() == 0)) return 1;
    if (!check(buffer.bind(owner, 1, now)) ||
        !check(!buffer.bind(other_logon, 2, now)) ||
        !check(!buffer.push(other_logon, 1, input.data(), input.size(), now))) return 1;
    for (int16_t frame = 1; frame <= 4; ++frame)
    {
        input.fill(frame);
        if (!check(buffer.push(owner, 1, input.data(), input.size(), now))) return 1;
    }
    output.fill(-1);
    if (!check(buffer.read(other_logon, 1, buffer.power_epoch(), output.data(), output.size(), now) == 0 && output.front() == 0) ||
        !check(buffer.read(other_session, 1, buffer.power_epoch(), output.data(), output.size(), now) == 0) ||
        !check(buffer.read(owner, 1, buffer.power_epoch(), output.data(), output.size(), now) == output.size() && output.front() == 2)) return 1;
    if (!check(!buffer.revoke(owner, 2)) || !check(!buffer.revoke(other_logon, 1))) return 1;
    if (!check(buffer.read(owner, 1, buffer.power_epoch(), output.data(), output.size(), now) == output.size() && output.front() == 3) ||
        !check(buffer.read(owner, 1, buffer.power_epoch(), output.data(), output.size(), now + capture_buffer::producer_watchdog_100ns) == 0 && output.front() == 0) ||
        !check(!buffer.bind(owner, 1, now)) ||
        !check(buffer.bind(other_logon, 2, now)) ||
        !check(!buffer.push(owner, 1, input.data(), input.size(), now)) ||
        !check(buffer.read(other_logon, 2, buffer.power_epoch(), output.data(), output.size(), now) == 0 && output.front() == 0)) return 1;
    if (!check(buffer.revoke(other_logon, 2))) return 1;
    if (!check(!buffer.push(other_logon, 2, input.data(), input.size(), now))) return 1;
    producer_control first_writer, second_writer;
    std::array<uint8_t, producer_control::header + producer_control::frame_bytes> request{};
    request[0] = 'R'; request[1] = 'M'; request[2] = 'C'; request[3] = '1';
    request[4] = 1; request[8] = 3;
    if (!check(producer_control::matches_grant(request.data(), 16, 3)) ||
        !check(!producer_control::matches_grant(request.data(), 16, 4)) ||
        !check(!producer_control::matches_grant(request.data(), 15, 3)) ||
        !check(!producer_control::matches_grant(request.data(), 16, 0)) ||
        !check(!first_writer.apply(buffer, request.data(), 16, false, owner, now)) ||
        !check(!first_writer.apply(buffer, request.data(), 15, true, owner, now)) ||
        !check(first_writer.apply(buffer, request.data(), 16, true, owner, now))) return 1;
    request[4] = 2;
    request[16] = 0xfe; request[17] = 0xff;
    if (!check(!first_writer.apply(buffer, request.data(), request.size() - 1, true, owner, now)) ||
        !check(!first_writer.apply(buffer, request.data(), request.size(), true, other_logon, now)) ||
        !check(!second_writer.apply(buffer, request.data(), request.size(), true, owner, now)) ||
        !check(first_writer.apply(buffer, request.data(), request.size(), true, owner, now))) return 1;
    request[4] = 3;
    if (!check(!first_writer.apply(buffer, request.data(), request.size(), true, owner, now)) ||
        !check(!first_writer.apply(buffer, request.data(), 16, false, owner, now)) ||
        !check(!first_writer.apply(buffer, request.data(), 16, true, other_session, now))) return 1;
    for (size_t reserved = 5; reserved < 8; ++reserved)
    {
        request[reserved] = 1;
        if (!check(!first_writer.apply(buffer, request.data(), 16, true, owner, now))) return 1;
        request[reserved] = 0;
    }
    request[8] = 4;
    if (!check(!first_writer.apply(buffer, request.data(), 16, true, owner, now)) ||
        !check(buffer.read(owner, 3, buffer.power_epoch(), output.data(), 1, now) == 1 && output.front() == -2)) return 1;
    request[4] = 2; request[8] = 3;
    first_writer.close(buffer);
    if (!check(buffer.read(owner, 3, buffer.power_epoch(), output.data(), output.size(), now) == 0 && output.front() == 0) ||
        !check(!first_writer.apply(buffer, request.data(), request.size(), true, owner, now))) return 1;
    request[4] = 1; request[8] = 4;
    if (!check(!first_writer.apply(buffer, request.data(), 16, true, owner, now)) ||
        !check(second_writer.apply(buffer, request.data(), 16, true, other_logon, now))) return 1;
    const auto after_watchdog = now + capture_buffer::producer_watchdog_100ns;
    producer_control replacement;
    request[8] = 5;
    if (!check(!second_writer.apply(buffer, request.data(), 16, true, other_logon, after_watchdog)) ||
        !check(replacement.apply(buffer, request.data(), 16, true, owner, after_watchdog))) return 1;
    request[4] = 2;
    if (!check(replacement.apply(buffer, request.data(), request.size(), true, owner, after_watchdog))) return 1;
    second_writer.close(buffer);
    if (!check(buffer.read(owner, 5, buffer.power_epoch(), output.data(), 1, after_watchdog) == 1 && output.front() == -2)) return 1;
    replacement.close(buffer);
    capture_buffer delayed_reader;
    constexpr auto max_age = capture_buffer::sample_max_age_100ns;
    input.fill(1);
    if (!check(delayed_reader.bind(owner, 1, now)) ||
        !check(delayed_reader.push(owner, 1, input.data(), input.size(), now)) ||
        !check(delayed_reader.read(owner, 1, delayed_reader.power_epoch(), output.data(), 1, now) == 1 && output.front() == 1)) return 1;
    input.fill(2);
    if (!check(delayed_reader.push(owner, 1, input.data(), input.size(), now + max_age - 1)) ||
        !check(delayed_reader.read(other_logon, 1, delayed_reader.power_epoch(), output.data(), output.size(), now + max_age) == 0 && output.front() == 0) ||
        !check(delayed_reader.read(owner, 1, delayed_reader.power_epoch(), output.data(), output.size(), now + max_age) == output.size() &&
            std::all_of(output.begin(), output.end(), [](int16_t sample) { return sample == 2; })) ||
        !check(delayed_reader.read(owner, 1, delayed_reader.power_epoch(), output.data(), output.size(), now + max_age) == 0)) return 1;
    if (argc == 2)
    {
        std::ifstream fixture(argv[1], std::ios::binary);
        if (!check(fixture.is_open())) return 1;
        capture_buffer replay;
        producer_control writer;
        int frames = 0;
        bool nonzero = false, stopped = false;
        for (uint8_t length[4]; fixture.read(reinterpret_cast<char*>(length), sizeof length);)
        {
            const size_t count = length[0] | (static_cast<size_t>(length[1]) << 8);
            if (!check(length[2] == 0 && length[3] == 0 && count >= 16 && count <= request.size() && !stopped) ||
                !check(static_cast<bool>(fixture.read(reinterpret_cast<char*>(request.data()), count))) ||
                !check(writer.apply(replay, request.data(), count, true, owner, now))) return 1;
            if (request[4] == 2)
            {
                ++frames;
                const auto denied = [&](logon_scope scope, uint64_t generation)
                {
                    output.fill(123);
                    return replay.read(scope, generation, replay.power_epoch(), output.data(), output.size(), now) == 0 &&
                        std::all_of(output.begin(), output.end(), [](int16_t sample) { return sample == 0; });
                };
                if (!check(denied(other_logon, 1)) || !check(denied(other_session, 1)) ||
                    !check(denied(owner, 2))) return 1;
                if (!check(replay.read(owner, 1, replay.power_epoch(), output.data(), output.size(), now) == output.size())) return 1;
                bool unchanged = true;
                for (size_t sample = 0; sample < output.size(); ++sample)
                {
                    const size_t offset = producer_control::header + sample * 2;
                    const uint16_t wire = request[offset] | (static_cast<uint16_t>(request[offset + 1]) << 8);
                    unchanged &= static_cast<uint16_t>(output[sample]) == wire;
                    nonzero |= output[sample] != 0;
                }
                if (!check(unchanged)) return 1;
            }
            stopped = request[4] == 3;
        }
        if (!check(fixture.eof() && fixture.gcount() == 0 && frames > 0 && nonzero && stopped) ||
            !check(replay.read(owner, 1, replay.power_epoch(), output.data(), output.size(), now) == 0 && output.front() == 0)) return 1;
    }
    capture_buffer power_cycle;
    const auto old_epoch = power_cycle.power_epoch();
    if (!check(power_cycle.accepts_power_epoch(old_epoch))) return 1;
    if (!check(power_cycle.bind(owner, 1, now)) ||
        !check(power_cycle.push(owner, 1, input.data(), input.size(), now))) return 1;
    power_cycle.set_powered(false);
    if (!check(power_cycle.power_epoch() == 0) ||
        !check(!power_cycle.accepts_power_epoch(old_epoch)) ||
        !check(!power_cycle.accepts_power_epoch(0)) ||
        !check(!power_cycle.bind(owner, 2, now)) ||
        !check(!power_cycle.push(owner, 1, input.data(), input.size(), now))) return 1;
    power_cycle.set_powered(false);
    power_cycle.set_powered(true);
    const auto resumed_epoch = power_cycle.power_epoch();
    power_cycle.set_powered(true);
    if (!check(resumed_epoch == old_epoch + 1) ||
        !check(!power_cycle.accepts_power_epoch(old_epoch)) ||
        !check(power_cycle.accepts_power_epoch(resumed_epoch))) return 1;
    if (!check(power_cycle.read(owner, 1, old_epoch, output.data(), output.size(), now) == 0 && output.front() == 0) ||
        !check(!power_cycle.bind(owner, 1, now)) ||
        !check(power_cycle.bind(owner, 2, now)) ||
        !check(power_cycle.read(owner, 2, resumed_epoch, output.data(), output.size(), now) == 0 && output.front() == 0)) return 1;
    input.fill(42);
    if (!check(!power_cycle.push(owner, 1, input.data(), input.size(), now)) ||
        !check(power_cycle.push(owner, 2, input.data(), input.size(), now))) return 1;
    // A file from the previous power epoch can close after the new writer begins.
    if (!check(!power_cycle.revoke(owner, 1)) || !check(!power_cycle.revoke(other_session, 2))) return 1;
    if (!check(power_cycle.read(owner, 1, old_epoch, output.data(), output.size(), now) == 0 &&
        std::all_of(output.begin(), output.end(), [](int16_t sample) { return sample == 0; })) ||
        !check(power_cycle.read(owner, 2, old_epoch, output.data(), output.size(), now) == 0 &&
        std::all_of(output.begin(), output.end(), [](int16_t sample) { return sample == 0; })) ||
        !check(power_cycle.read(owner, 2, resumed_epoch, output.data(), output.size(), now) == output.size() &&
        std::all_of(output.begin(), output.end(), [](int16_t sample) { return sample == 42; }))) return 1;
    std::printf("PASS %d virtual microphone PCM buffer isolation, overflow, watchdog and silence checks\n", checks);
}
