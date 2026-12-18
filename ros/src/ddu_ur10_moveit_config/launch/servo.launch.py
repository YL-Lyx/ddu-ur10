"""MoveIt Servo for the UR10 + SCHUNK EGH (simulation, ROS domain 0): lets the gamepad move the arm.

    ros2 launch ddu_ur10_bringup sim.launch.py               (1. the simulated robot)
    ros2 launch ddu_ur10_moveit_config moveit.launch.py      (2. MoveIt + RViz)
    ros2 launch ddu_ur10_moveit_config servo.launch.py       (3. this)
    python3 ~/DDU_UR10/sim/nodes/gamepad_teleop.py          (4. the gamepad node; DualSense-Bridge.ps1 on Windows)
All four at once: bash ~/DDU_UR10/sim/scripts/start_gamepad_sim.sh (or the Windows shortcut "UR10 Gamepad").

Settings: config/ur10_servo.yaml. The robot model comes from /robot_description, the gripper-aware SRDF and
joint limits from this package, as in moveit.launch.py. Servo collision checks use the planning scene of move_group.
"""
import os

import yaml
from ament_index_python.packages import get_package_share_directory
from launch import LaunchDescription
from launch.actions import RegisterEventHandler
from launch.event_handlers import OnProcessExit
from launch_ros.actions import Node
from moveit_configs_utils import MoveItConfigsBuilder


def generate_launch_description():
    here = get_package_share_directory("ddu_ur10_moveit_config")
    moveit_config = (
        MoveItConfigsBuilder(robot_name="ur", package_name="ur_moveit_config")
        .robot_description_semantic(os.path.join(here, "srdf", "ur10_egh.srdf.xacro"), {"name": "ur10"})
        .joint_limits(os.path.join(here, "config", "joint_limits.yaml"))
        .trajectory_execution(os.path.join(here, "config", "moveit_controllers.yaml"))
        .to_moveit_configs()
    )
    with open(os.path.join(here, "config", "ur10_servo.yaml")) as f:
        servo_yaml = yaml.safe_load(f)
    # The acceleration-limiting smoothing plugin needs these two at the top level (Servo aborts without them).
    servo_params = {"moveit_servo": servo_yaml, "update_period": servo_yaml["publish_period"],
                    "planning_group_name": servo_yaml["move_group_name"]}

    wait_robot_description = Node(
        package="ur_robot_driver", executable="wait_for_robot_description", output="screen"
    )
    servo = Node(
        package="moveit_servo",
        executable="servo_node",
        output="screen",
        parameters=[moveit_config.to_dict(), servo_params, {"use_sim_time": False}],
    )
    return LaunchDescription(
        [
            wait_robot_description,
            RegisterEventHandler(OnProcessExit(target_action=wait_robot_description, on_exit=[servo])),
        ]
    )
