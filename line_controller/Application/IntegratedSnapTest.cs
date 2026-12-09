using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static readonly TimeSpan SnapTestTimeout = TimeSpan.FromSeconds(4);
    private (string OperatorId, string CameraId, long SentAt)? _pendingSnap;

    private void StartSnapTest(string operatorId, CancellationToken token)
    {
        if (_pendingSnap is not null)
        {
            Reply(operatorId, AckStatus.Err, "CAM1 시험 촬영이 진행 중입니다.");
            return;
        }
        if (_mode != ControlMode.Manual || _state is not (RunState.Idle or RunState.Paused) ||
            HasActiveWafer || _unfinishedCycles.Count != 0 || _manualDeviceCommand is not null ||
            _clampMotion is not null || _dockReservation?.ManualOperatorId is not null)
        {
            Reply(operatorId, AckStatus.Err, "진행 중인 원판을 정리하고 라인을 정지한 뒤 수동 모드에서 촬영하세요.");
            return;
        }
        if (StoppedDeviceHoldReason(token) is { } reason)
        {
            Reply(operatorId, AckStatus.Err, reason);
            return;
        }

        // WPF 요청 번호는 유지하고, CAM1의 시험 응답은 별도의 장비 명령 번호로 대조한다.
        string cameraId = NewId();
        _pendingSnap = (operatorId, cameraId, Stopwatch.GetTimestamp());
        Send("line/r3/cmd", new { cmdId = cameraId, cmd = "SNAP_TEST" });
    }

    private bool ReportSnapTest(JsonElement body)
    {
        ExpireSnapTest();
        if (_pendingSnap is not { } pending || body.Str("cmdId") != pending.CameraId)
            return false;
        switch (body.Str("status"))
        {
            case "ERR":
                _pendingSnap = null;
                Reply(pending.OperatorId, AckStatus.Err, body.Str("reason") ?? "CAM1 시험 촬영에 실패했습니다.");
                break;
            case "DONE":
                _pendingSnap = null;
                if (body.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                    result.Int("discNo") is not null && result.Str("verdict") is { Length: > 0 } &&
                    result.TryGetProperty("dies", out var dies) && dies.ValueKind == JsonValueKind.Object)
                    Reply(pending.OperatorId, AckStatus.Done, result: result.Clone());
                else
                    Reply(pending.OperatorId, AckStatus.Err, "CAM1 시험 촬영 결과 형식을 확인하세요.");
                break;
        }
        // 시험 촬영 결과는 현재 생산 원판이나 검사 집계에 연결하지 않는다.
        return true;
    }

    private void ExpireSnapTest()
    {
        // CAM1은 기본 2초 동안 영상을 찾고, R1은 메시지 왕복 시간을 포함해 4초 대기한다.
        if (_pendingSnap is { } pending && Stopwatch.GetElapsedTime(pending.SentAt) >= SnapTestTimeout)
        {
            _pendingSnap = null;
            Reply(pending.OperatorId, AckStatus.Err, "CAM1 시험 촬영 응답을 확인하지 못했습니다.");
        }
    }
}
