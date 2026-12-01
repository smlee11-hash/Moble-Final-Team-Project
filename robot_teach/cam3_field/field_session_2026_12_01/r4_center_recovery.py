"""Select a retreat from a recognized taught pose before returning to CENTER."""


def center_route(angles, fields, tolerance=2.5, extra_routes=()):
    if len(angles)!=6:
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
    if not matches:raise ValueError('Unrecognized arm pose; CENTER recovery requires manual guidance')
    _,label,above=min(matches,key=lambda value:value[0])
    route=[]
    if above is not None:
        retreat=list(above);retreat[5]=angles[5]
        route.append((label+'_RETREAT',retreat))
    route.append(('CENTER',center))
    return route


def recover_center(robot, fields, extra_routes=()):
    robot.ready()
    if robot.robot.is_all_servo_enable()!=1:
        raise RuntimeError('Servo hold unconfirmed')
    route=center_route(robot.bench.angles(),fields,extra_routes=extra_routes)
    for _,pose in route:robot.helper.validate_pose(pose)
    robot.engaged=True
    if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1:
        raise RuntimeError('Stop/queue clear unconfirmed')
    if robot.robot.resume()!=1:raise RuntimeError('Resume unconfirmed')
    robot.field=fields['A']
    robot.field.travel_speed=40
    for _,pose in route:robot.move(pose)
    # Open only after reaching CENTER; never release at the pickup fixture.
    robot.gripper(False)
    if not robot.at_line_standby():raise RuntimeError('CENTER or fully open gripper unconfirmed')
    if not robot.stop():raise RuntimeError('CENTER stop unconfirmed')
    return route
