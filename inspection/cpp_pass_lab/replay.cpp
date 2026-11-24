#include "pass_controller.hpp"

#include <fstream>
#include <iostream>
#include <sstream>
#include <string>

namespace {

const char* outcomeName(cam1::Outcome outcome) {
    using cam1::Outcome;
    switch (outcome) {
        case Outcome::ResultReady: return "RESULT_READY";
        case Outcome::CaptureTimeout: return "CAPTURE_TIMEOUT";
        case Outcome::CameraStale: return "CAM1_STALE";
        case Outcome::None: return "";
    }
    return "";
}

bool readView(const std::string& name, cam1::DiscView& view) {
    if (name == "empty") {
        view = cam1::DiscView::Empty;
    } else if (name == "partial") {
        view = cam1::DiscView::Partial;
    } else if (name == "full") {
        view = cam1::DiscView::Full;
    } else {
        return false;
    }
    return true;
}

void printOutcome(cam1::Outcome outcome, const std::string& prefix) {
    if (outcome != cam1::Outcome::None) {
        std::cout << prefix << outcomeName(outcome) << '\n';
    }
}

bool replayLine(const std::string& line, cam1::PassController& controller) {
    std::istringstream fields(line);
    std::string command;
    if (!(fields >> command) || command.front() == '#') {
        return true;
    }

    std::int64_t milliseconds;
    if (!(fields >> milliseconds) || milliseconds < 0) {
        return false;
    }
    const cam1::Time time{milliseconds};
    const auto timePrefix = std::to_string(milliseconds) + " ";
    std::string extra;
    if (command == "tick") {
        if (fields >> extra) {
            return false;
        }
        printOutcome(controller.onTick(time), timePrefix + "- ");
        return true;
    }

    std::int64_t index;
    std::string viewName;
    cam1::DiscView view{};
    if (command != "frame" || !(fields >> index >> viewName) || index < 0 ||
        !readView(viewName, view) || (fields >> extra)) {
        return false;
    }
    const auto decision = controller.onFrame({index, time, view});
    const auto prefix = timePrefix + std::to_string(index) + " ";
    if (decision.exited) {
        std::cout << prefix << "ZONE_EMPTY\n";
    }
    if (decision.started) {
        std::cout << prefix << "START\n";
    }
    if (decision.collect) {
        std::cout << prefix << "COLLECT\n";
    }
    printOutcome(decision.outcome, prefix);
    return true;
}

}  // namespace

int main(int argc, char* argv[]) {
    if (argc != 2) {
        std::cerr << "Usage: cam1_pass_replay <observations.txt | ->\n";
        return 2;
    }
    std::ifstream file;
    std::istream* input = &std::cin;
    if (std::string(argv[1]) != "-") {
        file.open(argv[1]);
        if (!file) {
            std::cerr << "Cannot open " << argv[1] << '\n';
            return 2;
        }
        input = &file;
    }

    cam1::PassController controller;
    std::string line;
    int lineNumber = 0;
    while (std::getline(*input, line)) {
        ++lineNumber;
        if (!replayLine(line, controller)) {
            std::cerr << "Invalid observation at line " << lineNumber << '\n';
            return 2;
        }
    }
    if (!input->eof()) {
        std::cerr << "Error reading observations\n";
        return 2;
    }
}
