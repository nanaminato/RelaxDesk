#pragma once

#include <stddef.h>
#include <stdint.h>

namespace relaxdesk::microphone {

// The adapter must serialize these calls with its stream lock. This state
// owns no memory outside the device context.
struct logon_scope
{
    uint32_t session;
    uint64_t authentication_id;
    bool operator==(const logon_scope&) const = default;
};

class capture_buffer final
{
public:
    static constexpr size_t samples_per_frame = 960;
    static constexpr size_t capacity = samples_per_frame * 3;
    static constexpr uint64_t sample_max_age_100ns = 600'000;
    static constexpr uint64_t producer_watchdog_100ns = 1'500'000;

    bool bind(logon_scope identity, uint64_t generation, uint64_t now) noexcept
    {
        expire(now);
        if (!powered_ || active_ || identity.session == 0 || identity.authentication_id == 0 ||
            generation == 0 || generation <= generation_)
            return false;
        clear();
        identity_ = identity;
        generation_ = generation;
        last_write_ = now;
        active_ = true;
        return true;
    }

    bool revoke(logon_scope identity, uint64_t generation) noexcept
    {
        if (!matches(identity, generation)) return false;
        invalidate();
        return true;
    }

    void invalidate() noexcept
    {
        clear();
        active_ = false;
    }

    void set_powered(bool powered) noexcept
    {
        if (powered_ && !powered)
        {
            ++power_epoch_;
            invalidate();
        }
        powered_ = powered;
    }

    uint64_t power_epoch() const noexcept { return powered_ ? power_epoch_ : 0; }

    bool accepts_power_epoch(uint64_t epoch) const noexcept
    {
        return epoch != 0 && epoch == power_epoch();
    }

    bool push(logon_scope identity, uint64_t generation, const int16_t* data, size_t count, uint64_t now) noexcept
    {
        expire(now);
        if (!matches(identity, generation) || count != samples_per_frame || data == nullptr)
            return false;

        discard_expired_samples(now);
        // Keep the latest three frames and never queue an unbounded burst.
        if (used_ + count > capacity)
            discard(used_ + count - capacity);
        const size_t write_slot = (first_ + used_) % capacity;
        frame_time_[write_slot / samples_per_frame] = now;
        for (size_t i = 0; i < count; ++i)
            samples_[write_slot + i] = data[i];
        used_ += count;
        last_write_ = now;
        return true;
    }

    // identity must come from an authenticated application reader, not the
    // token of an audio service that happens to open a pin on its behalf.
    size_t read(logon_scope identity, uint64_t generation, uint64_t reader_power_epoch,
        int16_t* destination, size_t count, uint64_t now) noexcept
    {
        if (destination == nullptr || count > capacity)
            return 0;
        expire(now);
        discard_expired_samples(now);
        const size_t copied = accepts_power_epoch(reader_power_epoch) && matches(identity, generation)
            ? (count < used_ ? count : used_) : 0;
        for (size_t i = 0; i < copied; ++i)
        {
            size_t slot = (first_ + i) % capacity;
            destination[i] = samples_[slot];
            samples_[slot] = 0;
        }
        for (size_t i = copied; i < count; ++i)
            destination[i] = 0;
        first_ = (first_ + copied) % capacity;
        used_ -= copied;
        return copied;
    }

private:
    void discard_expired_samples(uint64_t now) noexcept
    {
        while (used_ != 0)
        {
            const uint64_t written = frame_time_[first_ / samples_per_frame];
            if (now - written < sample_max_age_100ns) break;
            discard(samples_per_frame - first_ % samples_per_frame);
        }
    }

    void discard(size_t count) noexcept
    {
        for (size_t i = 0; i < count; ++i)
            samples_[(first_ + i) % capacity] = 0;
        first_ = (first_ + count) % capacity;
        used_ -= count;
    }

    bool matches(logon_scope identity, uint64_t generation) const noexcept
    {
        return powered_ && active_ && identity == identity_ && generation == generation_;
    }

    void expire(uint64_t now) noexcept
    {
        if (active_ && (now < last_write_ || now - last_write_ >= producer_watchdog_100ns))
            invalidate();
    }

    void clear() noexcept
    {
        for (auto& sample : samples_) sample = 0;
        first_ = used_ = 0;
    }

    int16_t samples_[capacity]{};
    // Writes append a whole frame at a frame boundary, even after partial reads.
    uint64_t frame_time_[capacity / samples_per_frame]{};
    logon_scope identity_{};
    uint64_t generation_{};
    uint64_t last_write_{};
    size_t first_{};
    size_t used_{};
    bool active_{};
    uint64_t power_epoch_ = 1;
    bool powered_ = true;
};

}
