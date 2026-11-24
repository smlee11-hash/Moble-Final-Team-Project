#include "pass_controller.hpp"

#include <iostream>
#include <stdexcept>

namespace {

using namespace std::chrono_literals;
using cam1::DiscView;
using cam1::Outcome;
using cam1::PassController;
using cam1::Time;

void expect(bool condition, const char* message) {
    if (!condition) {
        throw std::runtime_error(message);
    }
}

void normalPassAndReentry() {
    PassController pass;
    expect(!pass.onFrame({1, 0ms, DiscView::Partial}).started && pass.zoneOccupied(),
           "Partial disc should occupy the zone and wait");
    const auto start = pass.onFrame({2, 30ms, DiscView::Full});
    expect(start.started && start.collect, "First full frame should start and count");
    expect(!pass.onFrame({2, 40ms, DiscView::Full}).collect, "Ignore duplicate frame");
    expect(!pass.onFrame({1, 45ms, DiscView::Full}).collect, "Ignore old frame");
    expect(!pass.onFrame({3, 60ms, DiscView::Partial}).collect, "Skip partial frame");
    for (int index = 4; index <= 9; ++index) {
        const auto step = pass.onFrame({index, Time{index * 30}, DiscView::Full});
        expect(!step.started && step.collect, "Count each distinct full frame");
        const auto expected = index == 9 ? Outcome::ResultReady : Outcome::None;
        expect(step.outcome == expected, "Only the seventh full frame can complete the pass");
    }
    const auto held = pass.onFrame({10, 3000ms, DiscView::Full});
    expect(!held.started && !held.collect && held.outcome == Outcome::None && pass.zoneOccupied(),
           "A disc held in view must not restart");

    for (int index = 11; index <= 14; ++index) {
        expect(!pass.onFrame({index, Time{3000 + index * 30}, DiscView::Empty}).exited,
               "Four empty frames may be missed detections");
    }
    pass.onFrame({15, 3450ms, DiscView::Partial});
    for (int index = 16; index <= 20; ++index) {
        const auto step = pass.onFrame({index, Time{3000 + index * 30}, DiscView::Empty});
        expect(step.exited == (index == 20), "Count five consecutive empty frames after seeing the disc");
    }
    expect(!pass.zoneOccupied(), "Release zone after confirmed exit");
    expect(pass.onFrame({21, 3630ms, DiscView::Full}).started, "Reentry should start a new pass");
}

void incompletePassExits() {
    PassController pass;
    pass.onFrame({1, 0ms, DiscView::Full});
    for (int index = 2; index <= 6; ++index) {
        const auto step = pass.onFrame({index, Time{index * 30}, DiscView::Empty});
        expect(step.outcome == (index == 6 ? Outcome::CaptureTimeout : Outcome::None),
               "Early exit must finalize exactly one failure");
        expect(step.exited == (index == 6), "Early exit releases the zone on the fifth empty frame");
    }
    expect(pass.onTick(1s) == Outcome::None, "Early exit must not report a second failure");
    expect(pass.onFrame({7, 1100ms, DiscView::Full}).started, "Early exit must allow another pass");
}

void pictureStops() {
    PassController pass;
    pass.onFrame({1, 0ms, DiscView::Full});
    expect(!pass.onFrame({1, 490ms, DiscView::Full}).collect, "Duplicate is not a fresh frame");
    expect(pass.onTick(500ms) == Outcome::None, "Allow the exact stale-time boundary");
    expect(pass.onTick(501ms) == Outcome::CameraStale, "Report stale before the capture deadline");
    expect(pass.onTick(2s) == Outcome::None, "Report stale only once");
    expect(!pass.onFrame({2, 2100ms, DiscView::Full}).started && pass.zoneOccupied(),
           "Recovered video showing the same disc must wait for its exit");
    for (int index = 3; index <= 7; ++index) {
        pass.onFrame({index, Time{2100 + index * 30}, DiscView::Empty});
    }
    expect(pass.onFrame({8, 2400ms, DiscView::Full}).started, "Can inspect after video recovers and zone clears");
}

void captureWindowEnds() {
    PassController pass;
    pass.onFrame({1, 0ms, DiscView::Full});
    expect(!pass.onFrame({2, 1900ms, DiscView::Partial}).collect, "Partial disc refreshes video but does not count");
    expect(pass.onTick(2s) == Outcome::None, "Allow the exact capture-time boundary");
    expect(pass.onTick(2001ms) == Outcome::CaptureTimeout, "Report a fresh but incomplete pass");
    expect(pass.onTick(2200ms) == Outcome::None, "Report timeout only once");
    expect(!pass.onFrame({3, 2300ms, DiscView::Full}).started, "Timeout leaves the disc latched until exit");

    PassController lateFrame;
    lateFrame.onFrame({1, 0ms, DiscView::Full});
    const auto step = lateFrame.onFrame({2, 2001ms, DiscView::Full});
    expect(!step.collect && step.outcome == Outcome::CaptureTimeout, "Reject a frame after the capture deadline");
}

void configurableCounts() {
    cam1::PassSettings settings;
    settings.framesPerPass = 1;
    settings.exitFrames = 1;
    PassController pass(settings);
    const auto step = pass.onFrame({1, 0ms, DiscView::Full});
    expect(step.started && step.collect && step.outcome == Outcome::ResultReady,
           "A single-frame pass can start, collect and complete together");
    expect(pass.onFrame({2, 10ms, DiscView::Empty}).exited, "Honor configured exit count");
}

void manualStartAndReset() {
    PassController pass;
    const auto waiting = pass.onFrame({1, 0ms, DiscView::Full}, false);
    expect(!waiting.started && !waiting.collect && pass.zoneOccupied() && !pass.handled(),
           "Keep the zone occupied while automatic start is disabled");
    const auto manual = pass.onFrame({2, 30ms, DiscView::Full}, true);
    expect(manual.started && manual.collect && pass.handled(), "A manual request can start a pass");
    expect(pass.onFrame({3, 60ms, DiscView::Full}, false).collect, "A started pass keeps collecting");
    pass.reset();
    expect(!pass.zoneOccupied() && !pass.handled() && pass.onTick(1s) == Outcome::None,
           "A new video source must clear the old pass and frame cache");
    expect(pass.onFrame({1, 1100ms, DiscView::Full}).started, "Accept a frame index from the new source");
}

}  // namespace

int main() {
    try {
        normalPassAndReentry();
        incompletePassExits();
        pictureStops();
        captureWindowEnds();
        configurableCounts();
        manualStartAndReset();
    } catch (const std::runtime_error& error) {
        std::cerr << "FAIL: " << error.what() << '\n';
        return 1;
    }
    std::cout << "Passed 6 CAM1 pass controller tests\n";
}
