#include "pass_controller.hpp"

namespace {

// Keep the C ABI flags in sync with PassDecision in r3/cpp_pass.py.
enum Decision : std::uint32_t {
    Started = 1 << 0,
    Collect = 1 << 1,
    Occupied = 1 << 2,
    Handled = 1 << 3,
    Ready = 1 << 4,
    CaptureTimeout = 1 << 5,
    CameraStale = 1 << 6,
};

std::uint32_t encode(const cam1::PassController& controller, cam1::Outcome outcome) {
    std::uint32_t flags = 0;
    if (controller.zoneOccupied()) flags |= Occupied;
    if (controller.handled()) flags |= Handled;
    switch (outcome) {
        case cam1::Outcome::ResultReady: return flags | Ready;
        case cam1::Outcome::CaptureTimeout: return flags | CaptureTimeout;
        case cam1::Outcome::CameraStale: return flags | CameraStale;
        case cam1::Outcome::None: return flags;
    }
    return flags;
}

}  // namespace

extern "C" {

__declspec(dllexport) cam1::PassController* cam1_pass_create(
    int framesPerPass, int exitFrames, double captureMs, double staleMs) noexcept {
    try {
        return new cam1::PassController({framesPerPass, exitFrames, cam1::Time{captureMs}, cam1::Time{staleMs}});
    } catch (...) {
        return nullptr;
    }
}

__declspec(dllexport) void cam1_pass_destroy(cam1::PassController* controller) noexcept {
    delete controller;
}

__declspec(dllexport) void cam1_pass_reset(cam1::PassController* controller) noexcept {
    controller->reset();
}

__declspec(dllexport) void cam1_pass_complete(cam1::PassController* controller) noexcept {
    controller->complete();
}

__declspec(dllexport) std::uint32_t cam1_pass_frame(
    cam1::PassController* controller, std::int64_t index, double receivedMs, int view, int allowStart) noexcept {
    const auto step = controller->onFrame(
        {index, cam1::Time{receivedMs}, static_cast<cam1::DiscView>(view)}, allowStart != 0);
    auto flags = encode(*controller, step.outcome);
    if (step.started) flags |= Started;
    if (step.collect) flags |= Collect;
    return flags;
}

__declspec(dllexport) std::uint32_t cam1_pass_tick(cam1::PassController* controller, double nowMs) noexcept {
    return encode(*controller, controller->onTick(cam1::Time{nowMs}));
}

}  // extern "C"
