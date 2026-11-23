#include "pass_controller.hpp"

#include <cmath>
#include <stdexcept>

namespace cam1 {

PassController::PassController(PassSettings settings) : settings_(settings) {
    if (settings_.framesPerPass < 1 || settings_.exitFrames < 1 ||
        settings_.captureTimeout <= Time::zero() || settings_.staleTimeout <= Time::zero() ||
        !std::isfinite(settings_.captureTimeout.count()) || !std::isfinite(settings_.staleTimeout.count())) {
        throw std::invalid_argument("Frame counts and timeouts must be positive");
    }
}

void PassController::reset() {
    *this = PassController(settings_);
}

void PassController::complete() {
    if (state_ == State::Collecting) {
        finish(Outcome::ResultReady);
    }
}

FrameDecision PassController::onFrame(const FrameObservation& frame, bool allowStart) {
    FrameDecision decision;
    if (lastIndex_ && frame.index <= *lastIndex_) {
        return decision;
    }
    lastIndex_ = frame.index;
    if (!lastFrameAt_ || frame.receivedAt > *lastFrameAt_) {
        lastFrameAt_ = frame.receivedAt;
    }

    if (frame.view != DiscView::Empty) {
        zoneOccupied_ = true;
        missingFrames_ = 0;
    } else if (zoneOccupied_ && ++missingFrames_ == settings_.exitFrames) {
        zoneOccupied_ = false;
        decision.exited = true;
        if (state_ == State::Collecting) {
            decision.outcome = finish(Outcome::CaptureTimeout);
            return decision;
        }
        state_ = State::WaitingForDisc;
    }

    decision.outcome = onTick(frame.receivedAt);
    if (decision.outcome != Outcome::None || frame.view != DiscView::Full ||
        state_ == State::WaitingForExit) {
        return decision;
    }

    if (state_ == State::WaitingForDisc) {
        if (!allowStart) {
            return decision;
        }
        state_ = State::Collecting;
        decision.started = true;
        startedAt_ = frame.receivedAt;
        collectedFrames_ = 0;
    }
    decision.collect = true;
    if (++collectedFrames_ == settings_.framesPerPass) {
        decision.outcome = finish(Outcome::ResultReady);
    }
    return decision;
}

Outcome PassController::onTick(Time now) {
    if (state_ != State::Collecting) {
        return Outcome::None;
    }
    if (now - *lastFrameAt_ > settings_.staleTimeout) {
        return finish(Outcome::CameraStale);
    }
    if (now - startedAt_ > settings_.captureTimeout) {
        return finish(Outcome::CaptureTimeout);
    }
    return Outcome::None;
}

Outcome PassController::finish(Outcome outcome) {
    state_ = zoneOccupied_ ? State::WaitingForExit : State::WaitingForDisc;
    return outcome;
}

}  // namespace cam1
