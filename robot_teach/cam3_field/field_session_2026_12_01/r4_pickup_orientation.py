"""Read-only J6 pickup planning. No motion commands are issued here."""
import copy
import hashlib
import json
import math


LIMIT = 180.0


class NoPickupPlan(RuntimeError):
    pass


def route_key(profile, shift):
    data = {k: profile[k] for k in ('pickJoints', 'aboveJoints', 'centerJoints')}
    data['shiftDeg'] = shift
    return hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()


def pickup_variant(profile, shift):
    if shift not in (0, -180, 180):
        raise ValueError('Only nominal or half-turn pickup variants are supported')
    result = copy.deepcopy(profile)
    for name in ('pickJoints', 'aboveJoints'):
        result[name][5] += shift
        if not math.isfinite(result[name][5]) or abs(result[name][5]) > LIMIT:
            raise ValueError('%s J6 %.2f outside +/-180' % (name, result[name][5]))
    return result


def _coords(robot, joints):
    value = robot.angles_to_coords(joints)
    if not isinstance(value, (list, tuple)) or len(value) != 6 or not all(
            isinstance(v, (int, float)) and math.isfinite(v) for v in value):
        raise ValueError('Pickup FK feedback invalid')
    return value


def plan_pickup(robot, profile, field_factory, slot, offset, alignment):
    """Try both jaw orientations against BOTH corrected destination poses.

    Preserve joints 1..5 and nominal teaching files. Change pickup orientation
    before gripping; never add 180 degrees to an already held wafer's target.
    Each alignment calculation uses its candidate pickup as its reference.
    """
    original = robot.field
    attempts = []
    try:
        for shift in (0, -180, 180):
            try:
                candidate = pickup_variant(profile, shift)
                field = field_factory(candidate)
                for name in ('pickJoints', 'aboveJoints'):
                    pose = candidate[name]
                    robot.helper.validate_pose(pose)
                    if shift:
                        before = _coords(robot.robot, profile[name])
                        after = _coords(robot.robot, pose)
                        if math.dist(before[:3], after[:3]) > .5:
                            raise ValueError('Half-turn changes pickup position')
                robot.field = field
                field.corrected_place(slot, offset)
                targets = []
                for seed in field.slots[slot]:
                    corrected = robot.shifted_joints(seed, offset)
                    aligned = robot.aligned_wrist(corrected, alignment)
                    if aligned[:5] != corrected[:5] or abs(aligned[5]) > LIMIT:
                        raise ValueError('Alignment changed arm pose or exceeded J6 limit')
                    targets.append(aligned)
                attempts.append({'shiftDeg': shift, 'valid': True})
                return {'profile': candidate, 'shiftDeg': shift, 'targets': targets,
                        'routeKey': route_key(profile, shift), 'attempts': attempts}
            except (ValueError, RuntimeError) as exc:
                attempts.append({'shiftDeg': shift, 'valid': False, 'reason': str(exc)})
        raise NoPickupPlan('No reachable pickup/placement orientation: ' +
                           json.dumps(attempts, ensure_ascii=False))
    finally:
        robot.field = original
