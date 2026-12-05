#pragma once

#include <stdint.h>

namespace relaxdesk::microphone {

class capture_position final
{
public:
    void reset(uint64_t now) noexcept
    {
        offset_ = remainder_ = frames_ = 0;
        previous_ = now;
    }

    void resume(uint64_t now) noexcept { previous_ = now; }
    uint64_t offset() const noexcept { return offset_; }
    uint64_t frames() const noexcept { return frames_; }

    uint64_t ticks_until_next_packet(uint32_t packet_frames, uint32_t rate) const noexcept
    {
        const auto remaining_frames = packet_frames - frames_ % packet_frames;
        const auto ticks_scaled = remaining_frames * ticks_per_second - remainder_;
        return (ticks_scaled + rate - 1) / rate;
    }

    static uint64_t packet_at_or_after(uint64_t frame, uint32_t packet_frames) noexcept
    {
        return packet_frames ? frame / packet_frames + (frame % packet_frames != 0) : 0;
    }

    // Exclude the oldest slot once capture has begun overwriting any part of it.
    static uint64_t first_readable_packet(uint64_t captured, uint32_t packet_frames, uint32_t buffer_frames) noexcept
    {
        return captured <= buffer_frames ? 0 : packet_at_or_after(captured - buffer_frames, packet_frames);
    }

    void advance(uint64_t now, uint32_t frames, uint32_t rate, uint32_t alignment) noexcept
    {
        if (frames == 0 || now < previous_) return;
        const auto ticks = now - previous_;
        const auto fraction = ticks % ticks_per_second * rate + remainder_;
        const auto samples = ticks / ticks_per_second * rate + fraction / ticks_per_second;
        frames_ += samples;
        remainder_ = fraction % ticks_per_second;
        offset_ = (offset_ + (samples % frames) * alignment) % (static_cast<uint64_t>(frames) * alignment);
        previous_ = now;
    }

private:
    static constexpr uint64_t ticks_per_second = 10'000'000;
    uint64_t offset_{}, previous_{}, remainder_{}, frames_{};
};

}
