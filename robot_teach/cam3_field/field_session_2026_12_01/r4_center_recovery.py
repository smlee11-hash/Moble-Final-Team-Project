"""Select a retreat from a recognized taught pose before returning to CENTER."""
import math


class UnrecognizedArmPose(ValueError):
    pass


def center_route(angles, fields, tolerance=2.5, extra_routes=()):
    if (len(angles)!=6 or any(type(a) not in (int,float) or not math.isfinite(a) for a in angles)):
        raise ValueError('Current joint feedback invalid')
    center=list(fields['A'].center)
    if max(abs(a-b) for a,b in zip(angles,center))<=tolerance:
        return [('CENTER',center)]
    matches=[]
    for dock,field in fields.items():
        poses=[('PICK',field.pick_joints,field.above),('PICK_ABOVE',field.above,None)]
        for slot,(above,place) in field.slots.items():
            poses.extend([(dock+slot+'_PLACE',place,above),(dock+slot+'_ABOVE',above,None)])
        for label,pose,retreat in poses:
            # Alignment changes J6. Match arm geometry, retaining actual J6
            # on the retreat so the gripper does not spin beside a fixture.
            error=max(abs(a-b) for a,b in zip(angles[:5],pose[:5]))
            if error<=tolerance:matches.append((error,label,retreat))
    for label,above,place in extra_routes:
        for pose,retreat in ((above,None),(place,above)):
            error=max(abs(a-b) for a,b in zip(angles[:5],pose[:5]))
            if error<=tolerance:matches.append((error,label,retreat))
    if not matches:raise UnrecognizedArmPose('Unrecognized arm pose; CENTER recovery requires manual guidance')
    _,label,above=min(matches,key=lambda value:value[0])
    route=[]
    if above is not None:
        retreat=list(above);retreat[5]=angles[5]
        route.append((label+'_RETREAT',retreat))
    route.append(('CENTER',center))
    return route


def recover_center(robot, fields, extra_routes=(), allow_near_center=False):
    robot.ready()
    if robot.robot.is_all_servo_enable()!=1:
        raise RuntimeError('Servo hold unconfirmed')
    angles=robot.bench.angles()
    try:
        route=center_route(angles,fields,extra_routes=extra_routes)
    except UnrecognizedArmPose:
        # The local operator has separately confirmed an empty gripper and
        # clear, stopped workspace. This exception never extends HOME/manual.
        if not allow_near_center:
            raise
        center=list(fields['A'].center)
        if max(abs(a-b) for a,b in zip(angles,center))>20:
            raise ValueError('Outside 20deg near-CENTER range; manual guidance required')
        if robot.robot.is_moving()!=0:
            raise RuntimeError('Robot must be stopped before near-CENTER recovery')
        jaws=robot.jaw_references
        jaw=robot.jaw_value()
        if jaws is None or type(jaw) is not int or abs(jaw-jaws[1])>5:
            raise RuntimeError('Near-CENTER recovery requires an empty, fully open gripper')
        route=[('CENTER',center)]
    for _,pose in route:robot.helper.validate_pose(pose)
    robot.engaged=True
    if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1:
        raise RuntimeError('Stop/queue clear unconfirmed')
    if robot.robot.resume()!=1:raise RuntimeError('Resume unconfirmed')
    robot.field=fields['A']
    previous_speed=robot.field.travel_speed
    robot.field.travel_speed=10
    try:
        for _,pose in route:robot.move(pose)
    finally:
        robot.field.travel_speed=previous_speed
    # Open only after reaching CENTER; never release at the pickup fixture.
    robot.gripper(False)
    if not robot.at_line_standby():raise RuntimeError('CENTER or fully open gripper unconfirmed')
    if not robot.stop():raise RuntimeError('CENTER stop unconfirmed')
    return route


def manual_command(robot, fields, ng_route, command, args):
    """Confirmed joint routes only; HOME never implicitly opens the gripper."""
    robot.ready()
    if robot.robot.is_all_servo_enable()!=1:
        raise RuntimeError('Servo hold unconfirmed')
    angles=robot.bench.angles()
    extra=[('NG',ng_route[0],ng_route[1])] if ng_route is not None else []
    retreat=center_route(angles,fields,extra_routes=extra)
    poses={'CENTER':fields['A'].center,'PICK_ABOVE':fields['A'].above}
    for dock,field in fields.items():
        for slot,(above,_) in field.slots.items():poses[dock+slot+'_ABOVE']=above
    if ng_route is not None:poses['NG_ABOVE']=ng_route[0]
    if command=='GRIPPER_SET':
        target=args.get('target')
        if target not in ('OPEN','CLOSED'):raise ValueError('Gripper target must be OPEN or CLOSED')
        route=[]
    else:
        target='CENTER' if command=='ROBOT_HOME' else args.get('poseId')
        if target not in poses:raise ValueError('Unverified pose; allowed: '+', '.join(sorted(poses)))
        route=retreat+([] if target=='CENTER' else [(target,poses[target])])
        for _,pose in route:robot.helper.validate_pose(pose)
    robot.engaged=True
    if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1:
        raise RuntimeError('Stop/queue clear unconfirmed')
    if robot.robot.resume()!=1:raise RuntimeError('Resume unconfirmed')
    if command=='GRIPPER_SET':
        jaw=robot.fast_gripper(target=='CLOSED',contact=False)
        expected=robot.jaw_references[0 if target=='CLOSED' else 1]
        if abs(jaw-expected)>5:raise RuntimeError('Gripper target not reached; actual grasp unconfirmed')
        result={'gripperState':target,'gripperValue':jaw,'graspConfirmed':None}
    else:
        for _,pose in route:robot.move(pose)
        actual=robot.bench.angles()
        if max(abs(a-b) for a,b in zip(actual,poses[target]))>robot.field.pose_deg:
            raise RuntimeError('Manual target angle feedback outside tolerance')
        result={'poseId':target}
    if robot.robot.is_moving()!=0 or not robot.stop():raise RuntimeError('Final stopped feedback unconfirmed')
    return result
