#pragma once
#include "capture_buffer.h"

namespace relaxdesk::microphone {

// Buffered write request, entirely little-endian. The kernel dispatch
// supplies the verified producer scope, writer identity and monotonic time.
class producer_control final
{
public:
    static constexpr uint32_t submit_control_code = 0x0022A100;
    static constexpr uint32_t protocol = 0x31434D52; // RMC1
    static constexpr size_t header = 16;
    static constexpr size_t frame_bytes = capture_buffer::samples_per_frame * 2;

    static bool matches_grant(const uint8_t* bytes, size_t size, uint64_t generation) noexcept
    {
        return bytes && size >= header && generation != 0 && little(bytes + 8, 8) == generation;
    }

    bool apply(capture_buffer& buffer, const uint8_t* bytes, size_t size,
        bool verified_writer, logon_scope target, uint64_t now) noexcept
    {
        if (!verified_writer || bytes == nullptr || size < header ||
            little(bytes, 4) != protocol || bytes[5] || bytes[6] || bytes[7])
            return false;
        const uint64_t generation = little(bytes + 8, 8);
        switch (bytes[4])
        {
        case 1:
            if (bound_once_ || size != header || !buffer.bind(target, generation, now)) return false;
            bound_once_ = true;
            owner_ = target;
            generation_ = generation;
            return true;
        case 2:
            if (size != header + frame_bytes || !owns(target, generation)) return false;
            for (size_t i = 0; i < capture_buffer::samples_per_frame; ++i)
                staging_[i] = static_cast<int16_t>(little(bytes + header + i * 2, 2));
            {
                const bool accepted = buffer.push(target, generation, staging_,
                    capture_buffer::samples_per_frame, now);
                for (auto& sample : staging_) sample = 0;
                return accepted;
            }
        case 3:
            if (size != header || !owns(target, generation)) return false;
            close(buffer);
            return true;
        default:
            return false;
        }
    }

    // Run under the same device lock on file context cleanup.
    void close(capture_buffer& buffer) noexcept
    {
        if (generation_ != 0) buffer.revoke(owner_, generation_);
        owner_ = {};
        generation_ = 0;
    }

private:
    bool owns(logon_scope target, uint64_t generation) const noexcept
    {
        return generation_ != 0 && generation_ == generation && owner_ == target;
    }

    static uint64_t little(const uint8_t* value, size_t length) noexcept
    {
        uint64_t result = 0;
        for (size_t i = 0; i < length; ++i) result |= static_cast<uint64_t>(value[i]) << (8 * i);
        return result;
    }

    int16_t staging_[capture_buffer::samples_per_frame]{};
    logon_scope owner_{};
    uint64_t generation_{};
    bool bound_once_{};
};
}
