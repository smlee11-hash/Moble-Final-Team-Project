#pragma once

#include <chrono>
#include <cstdint>
#include <optional>

namespace cam1 {

using Time = std::chrono::duration<double, std::milli>;

enum class DiscView { Empty, Partial, Full };
enum class Outcome { None, ResultReady, CaptureTimeout, CameraStale };

struct PassSettings {
    int framesPerPass = 7;
    int exitFrames = 5;
    Time captureTimeout{2000};
    Time staleTimeout{500};
};

struct FrameObservation {
    std::int64_t index;
    Time receivedAt;
    DiscView view;
};

struct FrameDecision {
    bool started = false;
    bool collect = false;
    bool exited = false;
    Outcome outcome = Outcome::None;
};

class PassController {
public:
    explicit PassController(PassSettings settings = {});

    // Input times use the same monotonic clock. The caller judges a collected
    // frame before finalizing its inspection result.
    FrameDecision onFrame(const FrameObservation& frame, bool allowStart = true);
    Outcome onTick(Time now);
    bool zoneOccupied() const { return zoneOccupied_; }
    bool handled() const { return state_ != State::WaitingForDisc; }
    void complete();
    void reset();

private:
    enum class State { WaitingForDisc, Collecting, WaitingForExit };

    Outcome finish(Outcome outcome);

    PassSettings settings_;
    State state_ = State::WaitingForDisc;
    bool zoneOccupied_ = false;
    int missingFrames_ = 0;
    int collectedFrames_ = 0;
    Time startedAt_{};
    std::optional<std::int64_t> lastIndex_;
    std::optional<Time> lastFrameAt_;
};

}  // namespace cam1
