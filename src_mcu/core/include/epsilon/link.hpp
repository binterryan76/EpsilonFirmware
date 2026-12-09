#pragma once

/// @file
/// The link layer: reliable, in-order delivery of frames over a lossy byte stream, the same on the board and on the
/// host (LinkWindow.cs). See "Link" in documentation/obsidian/Epsilon Firmware/Epsilon Firmware/Communication Protocol.md.
///
/// A frame's content (before epsilon::framing adds the CRC and COBS) is a 3-byte header and a payload:
///   [sequence number][ack: the next sequence number this side expects][flags][payload ...]
/// Frames with a payload are numbered and kept until acked (go-back-N with cumulative acks). A frame without a payload
/// only carries an ack (and maybe a NAK), so it is not numbered and never acked. Control frames (RESYNC, RESYNC_ACK)
/// start a link session; UNSEQUENCED frames carry an idempotent message outside the numbering.

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

#include "epsilon/framing.hpp"

namespace epsilon::link
{
    /// Header bytes at the start of every frame's content.
    inline constexpr std::size_t HEADER_LENGTH = 3;

    /// The longest payload a frame carries.
    inline constexpr std::size_t MAX_PAYLOAD = framing::MAX_CONTENT_LENGTH - HEADER_LENGTH;

    /// The most frames either side may have sent but not had acked. Half the sequence space, so a sequence number is
    /// never ambiguous between "old" and "new".
    inline constexpr std::size_t MAX_WINDOW = 128;

    /// Bytes of a RESYNC or RESYNC_ACK payload: the 32-bit session id, little endian.
    inline constexpr std::size_t SESSION_ID_LENGTH = 4;

    /// Bits of a frame's flags byte.
    namespace flags
    {
        /// A numbered frame the receiver acts on as soon as it arrives, even ahead of a missing frame.
        inline constexpr std::uint8_t IMMEDIATE = 0x01;
        /// The receiver saw a gap or a corrupted frame: resend every unacked frame from the ack onward.
        inline constexpr std::uint8_t NAK = 0x02;
        /// Control: "I reset my link to a new session (payload: its id); reset yours". Not numbered.
        inline constexpr std::uint8_t RESYNC = 0x04;
        /// Control: "I reset my link to the session in the payload". Answers RESYNC. Not numbered.
        inline constexpr std::uint8_t RESYNC_ACK = 0x08;
        /// A message outside the numbering, acted on whenever it arrives and possibly more than once. Only for
        /// idempotent messages (the host's emergency stop fast path). Its ack field is ignored.
        inline constexpr std::uint8_t UNSEQUENCED = 0x10;
    }

    /// A payload the link hands to its owner.
    struct Delivery
    {
        std::span<const std::uint8_t> payload; ///< The frame's payload (valid until the next call into the link).
        std::uint8_t sequence = 0;             ///< The frame's sequence number (0 for an unsequenced frame).
        bool immediate = false;                ///< True for an IMMEDIATE frame.
        bool unsequenced = false;              ///< True for an UNSEQUENCED frame.
        /// For an IMMEDIATE frame delivered ahead of missing frames: how many numbered frames before it are still
        /// missing. 0 when delivered in order.
        std::uint8_t ahead = 0;
    };

    /// What a call to Link::receive() did, for the owner.
    struct ReceiveResult
    {
        bool valid = false;         ///< False if the content was too short to be a frame.
        bool session_reset = false; ///< The peer started a new session: every unacked frame was discarded.
    };

    /// Timing of the link, in board clock ticks (or host ticks on the host side).
    struct Timing
    {
        std::uint64_t resend_timeout = 0; ///< Resend every unacked frame if nothing is acked for this long.
        std::uint64_t ack_delay = 0;      ///< Send an ack-only frame this long after receiving, if nothing else went.
    };

    /// One side of a link. Both directions use the same rules.
    /// @tparam Window The most numbered frames this side keeps unacked (at most MAX_WINDOW).
    template <std::size_t Window>
    class Link
    {
        static_assert(Window > 0 && Window <= MAX_WINDOW, "the window must be 1 to MAX_WINDOW frames");

    public:
        /// Sets the timing and forgets any session. The link sends nothing numbered until a session exists.
        /// @param timing Resend timeout and ack delay in ticks.
        void init(Timing timing)
        {
            timing_ = timing;
            has_session_ = false;
            pending_session_ = false;
            reset_sequences();
        }

        /// Starts a new session as the initiator: forgets every unacked frame and sends RESYNC until the peer answers.
        /// @param session_id The new session's id; must differ from the peer's current one.
        /// @param now The current tick.
        void start_session(std::uint32_t session_id, std::uint64_t now)
        {
            reset_sequences();
            has_session_ = false;
            pending_session_ = true;
            pending_id_ = session_id;
            resync_due_at_ = now;
            resync_sent_ = false;
        }

        /// @return True once a session exists, so numbered frames can be sent and received.
        bool has_session() const
        {
            return has_session_ && !pending_session_;
        }

        /// @return How many more numbered frames can be queued now.
        std::size_t free_slots() const
        {
            return Window - count();
        }

        /// @return How many timeout resends happened since anything was last received from the peer.
        std::uint32_t resends_without_reply() const
        {
            return resends_without_reply_;
        }

        /// @return The next sequence number this side expects from the peer.
        std::uint8_t expected() const
        {
            return expected_;
        }

        /// Queues a numbered frame for sending. It is sent by the next poll() and kept until acked.
        /// @param payload The payload (1 to MAX_PAYLOAD bytes).
        /// @param immediate True to mark the frame IMMEDIATE.
        /// @return False if the payload is empty or too long, there is no session, or the window is full.
        bool queue(std::span<const std::uint8_t> payload, bool immediate)
        {
            if (payload.empty() || payload.size() > MAX_PAYLOAD || !has_session() || free_slots() == 0)
            {
                return false;
            }
            Slot& slot = slots_[next_sequence_ % Window];
            slot.length = static_cast<std::uint8_t>(payload.size());
            slot.flags = immediate ? flags::IMMEDIATE : 0;
            for (std::size_t i = 0; i < payload.size(); ++i)
            {
                slot.payload[i] = payload[i];
            }
            ++next_sequence_;
            return true;
        }

        /// Handles a received frame's content (after epsilon::framing::decode()).
        /// @param content The frame's content.
        /// @param now The current tick.
        /// @param deliver Called with each Delivery to act on. For an in-order numbered frame it returns false to
        /// refuse the frame for now (for example while the command buffer is full); the frame is then not acked and
        /// the peer sends it again later. Its result is ignored for other deliveries.
        /// @return What happened.
        template <typename Deliver>
        ReceiveResult receive(std::span<const std::uint8_t> content, std::uint64_t now, Deliver&& deliver)
        {
            ReceiveResult result{};
            if (content.size() < HEADER_LENGTH)
            {
                return result;
            }
            result.valid = true;
            resends_without_reply_ = 0;

            const std::uint8_t sequence = content[0];
            const std::uint8_t ack = content[1];
            const std::uint8_t frame_flags = content[2];
            const std::span<const std::uint8_t> payload = content.subspan(HEADER_LENGTH);

            if ((frame_flags & (flags::RESYNC | flags::RESYNC_ACK)) != 0)
            {
                if (payload.size() < SESSION_ID_LENGTH)
                {
                    return result;
                }
                const std::uint32_t id = static_cast<std::uint32_t>(payload[0]) |
                    (static_cast<std::uint32_t>(payload[1]) << 8) | (static_cast<std::uint32_t>(payload[2]) << 16) |
                    (static_cast<std::uint32_t>(payload[3]) << 24);
                if ((frame_flags & flags::RESYNC) != 0)
                {
                    // A repeated RESYNC for the current session (its ack was lost) is only answered again.
                    if (!has_session_ || pending_session_ || id != session_id_)
                    {
                        reset_sequences();
                        has_session_ = true;
                        pending_session_ = false;
                        session_id_ = id;
                        result.session_reset = true;
                    }
                    resync_ack_due_ = true;
                    resync_ack_id_ = id;
                }
                else if (pending_session_ && id == pending_id_)
                {
                    pending_session_ = false;
                    has_session_ = true;
                    session_id_ = id;
                }
                return result;
            }

            if ((frame_flags & flags::UNSEQUENCED) != 0)
            {
                if (!payload.empty())
                {
                    deliver(Delivery{payload, 0, true, true, 0});
                }
                return result;
            }

            if (!has_session())
            {
                // A peer that still has a session from before this side started (or restarted): ask it to start over.
                if (!pending_session_ && start_session_on_demand_)
                {
                    start_session(next_session_id_++, now);
                }
                return result;
            }

            handle_ack(ack, (frame_flags & flags::NAK) != 0, now);
            if (payload.empty())
            {
                return result;
            }

            const std::uint8_t distance = static_cast<std::uint8_t>(sequence - expected_);
            if (distance == 0)
            {
                Delivery delivery{payload, sequence, (frame_flags & flags::IMMEDIATE) != 0, false, 0};
                if (!deliver(delivery))
                {
                    // Refused for now: not acked, so the peer resends it.
                    request_ack(now);
                    return result;
                }
                advance_expected();
                request_ack(now);
            }
            else if (distance < MAX_WINDOW)
            {
                // Ahead of a missing frame. Only immediate frames are acted on; the gap is reported once.
                if ((frame_flags & flags::IMMEDIATE) != 0 && !applied_ahead(sequence))
                {
                    set_applied_ahead(sequence, true);
                    deliver(Delivery{payload, sequence, true, false, distance});
                }
                if (!nak_sent_)
                {
                    nak_due_ = true;
                    nak_sent_ = true;
                }
                request_ack(now);
            }
            else
            {
                // Already received (the peer missed the ack): ack again.
                request_ack(now);
            }
            return result;
        }

        /// Notes a frame that failed its CRC or COBS check, so the peer is asked to resend.
        void corrupted_frame_received()
        {
            if (has_session() && !nak_sent_)
            {
                nak_due_ = true;
                nak_sent_ = true;
            }
        }

        /// Sends whatever is due: RESYNC and RESYNC_ACK control frames, new and resent numbered frames, and ack-only
        /// frames.
        /// @param now The current tick.
        /// @param transmit Called with each frame's content (valid only during the call); returns false if there is
        /// no room to send it now, which stops this poll.
        template <typename Transmit>
        void poll(std::uint64_t now, Transmit&& transmit)
        {
            std::array<std::uint8_t, framing::MAX_CONTENT_LENGTH> frame{};

            if (resync_ack_due_)
            {
                if (!transmit(control_frame(frame, flags::RESYNC_ACK, resync_ack_id_)))
                {
                    return;
                }
                resync_ack_due_ = false;
            }

            if (pending_session_)
            {
                if (now >= resync_due_at_)
                {
                    if (!transmit(control_frame(frame, flags::RESYNC, pending_id_)))
                    {
                        return;
                    }
                    if (resync_sent_)
                    {
                        ++resends_without_reply_;
                    }
                    resync_sent_ = true;
                    resync_due_at_ = now + timing_.resend_timeout;
                }
                return;
            }
            if (!has_session_)
            {
                return;
            }

            // Resend everything unacked if nothing has been acked for a while.
            if (transmitted() > 0 && now - last_progress_at_ >= timing_.resend_timeout)
            {
                unsent_from_ = send_base_;
                last_progress_at_ = now;
                ++resends_without_reply_;
            }

            while (unsent_from_ != next_sequence_)
            {
                const Slot& slot = slots_[unsent_from_ % Window];
                frame[0] = unsent_from_;
                frame[1] = expected_;
                frame[2] = static_cast<std::uint8_t>(slot.flags | take_nak());
                for (std::size_t i = 0; i < slot.length; ++i)
                {
                    frame[HEADER_LENGTH + i] = slot.payload[i];
                }
                if (!transmit(std::span<const std::uint8_t>(frame.data(), HEADER_LENGTH + slot.length)))
                {
                    return;
                }
                if (unsent_from_ == send_base_)
                {
                    last_progress_at_ = now;
                }
                ++unsent_from_;
                if (static_cast<std::uint8_t>(unsent_from_ - send_base_) > transmitted())
                {
                    sent_until_ = unsent_from_;
                }
                ack_due_ = false;
            }

            if (nak_due_ || (ack_due_ && now - ack_requested_at_ >= timing_.ack_delay))
            {
                frame[0] = 0;
                frame[1] = expected_;
                frame[2] = take_nak();
                if (!transmit(std::span<const std::uint8_t>(frame.data(), HEADER_LENGTH)))
                {
                    return;
                }
                ack_due_ = false;
            }
        }

        /// @param now The current tick.
        /// @return The tick by which poll() should next be called (now if something is due).
        std::uint64_t next_deadline(std::uint64_t now) const
        {
            std::uint64_t deadline = UINT64_MAX;
            if (resync_ack_due_ || nak_due_ || (has_session() && unsent_from_ != next_sequence_))
            {
                return now;
            }
            if (pending_session_)
            {
                deadline = resync_due_at_;
            }
            if (has_session() && transmitted() > 0)
            {
                deadline = min(deadline, last_progress_at_ + timing_.resend_timeout);
            }
            if (ack_due_)
            {
                deadline = min(deadline, ack_requested_at_ + timing_.ack_delay);
            }
            return deadline;
        }

        /// Lets a side without a session start one when the peer sends it numbered frames (the board does this after
        /// it restarts). The ids it uses count up from @p first_id.
        /// @param first_id The first session id to use.
        void start_sessions_on_demand(std::uint32_t first_id)
        {
            start_session_on_demand_ = true;
            next_session_id_ = first_id;
        }

    private:
        /// A numbered frame kept until acked.
        struct Slot
        {
            std::uint8_t length = 0;                        ///< Payload bytes.
            std::uint8_t flags = 0;                         ///< IMMEDIATE or 0.
            std::array<std::uint8_t, MAX_PAYLOAD> payload{}; ///< The payload.
        };

        static constexpr std::uint64_t min(std::uint64_t a, std::uint64_t b)
        {
            return a < b ? a : b;
        }

        /// Frames queued but not acked.
        std::size_t count() const
        {
            return static_cast<std::uint8_t>(next_sequence_ - send_base_);
        }

        /// Frames sent at least once but not acked.
        std::size_t transmitted() const
        {
            return static_cast<std::uint8_t>(sent_until_ - send_base_);
        }

        void reset_sequences()
        {
            send_base_ = 0;
            next_sequence_ = 0;
            unsent_from_ = 0;
            sent_until_ = 0;
            expected_ = 0;
            applied_ahead_.fill(0);
            nak_due_ = false;
            nak_sent_ = false;
            ack_due_ = false;
            resends_without_reply_ = 0;
        }

        void handle_ack(std::uint8_t ack, bool nak, std::uint64_t now)
        {
            const std::size_t acked = static_cast<std::uint8_t>(ack - send_base_);
            if (acked <= transmitted())
            {
                if (acked > 0)
                {
                    // A resend may have rewound unsent_from_ behind the new base.
                    if (static_cast<std::uint8_t>(unsent_from_ - send_base_) < acked)
                    {
                        unsent_from_ = ack;
                    }
                    send_base_ = ack;
                    last_progress_at_ = now;
                }
                if (nak)
                {
                    unsent_from_ = send_base_;
                }
            }
        }

        void advance_expected()
        {
            ++expected_;
            nak_sent_ = false;
            // Immediate frames already acted on ahead of the gap count as received.
            while (applied_ahead(expected_))
            {
                set_applied_ahead(expected_, false);
                ++expected_;
            }
        }

        void request_ack(std::uint64_t now)
        {
            if (!ack_due_)
            {
                ack_due_ = true;
                ack_requested_at_ = now;
            }
        }

        std::uint8_t take_nak()
        {
            const std::uint8_t nak = nak_due_ ? flags::NAK : 0;
            nak_due_ = false;
            return nak;
        }

        bool applied_ahead(std::uint8_t sequence) const
        {
            return (applied_ahead_[sequence / 8] & (1u << (sequence % 8))) != 0;
        }

        void set_applied_ahead(std::uint8_t sequence, bool applied)
        {
            const auto bit = static_cast<std::uint8_t>(1u << (sequence % 8));
            applied_ahead_[sequence / 8] =
                static_cast<std::uint8_t>(applied ? (applied_ahead_[sequence / 8] | bit) : (applied_ahead_[sequence / 8] & ~bit));
        }

        static std::span<const std::uint8_t> control_frame(std::array<std::uint8_t, framing::MAX_CONTENT_LENGTH>& frame,
            std::uint8_t frame_flags, std::uint32_t id)
        {
            frame[0] = 0;
            frame[1] = 0;
            frame[2] = frame_flags;
            for (std::size_t i = 0; i < SESSION_ID_LENGTH; ++i)
            {
                frame[HEADER_LENGTH + i] = static_cast<std::uint8_t>(id >> (8 * i));
            }
            return std::span<const std::uint8_t>(frame.data(), HEADER_LENGTH + SESSION_ID_LENGTH);
        }

        Timing timing_{};
        std::array<Slot, Window> slots_{};
        std::uint8_t send_base_ = 0;      ///< Oldest unacked sequence number.
        std::uint8_t next_sequence_ = 0;  ///< Sequence number of the next queued frame.
        std::uint8_t unsent_from_ = 0;    ///< First queued frame not (re)sent yet.
        std::uint8_t sent_until_ = 0;     ///< One past the last frame sent at least once.
        std::uint8_t expected_ = 0;       ///< Next sequence number expected from the peer.
        std::array<std::uint8_t, 32> applied_ahead_{}; ///< Immediate frames acted on ahead of a gap, by sequence.
        std::uint64_t last_progress_at_ = 0;
        std::uint64_t ack_requested_at_ = 0;
        std::uint64_t resync_due_at_ = 0;
        std::uint32_t session_id_ = 0;
        std::uint32_t pending_id_ = 0;
        std::uint32_t resync_ack_id_ = 0;
        std::uint32_t next_session_id_ = 1;
        std::uint32_t resends_without_reply_ = 0;
        bool has_session_ = false;
        bool pending_session_ = false;
        bool resync_sent_ = false;
        bool start_session_on_demand_ = false;
        bool resync_ack_due_ = false;
        bool ack_due_ = false;
        bool nak_due_ = false;
        bool nak_sent_ = false;
    };
}
