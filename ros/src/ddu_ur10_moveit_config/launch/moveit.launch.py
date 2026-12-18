"""MoveIt + RViz for the UR10 + SCHUNK EGH: the simulation (ROS domain 0) or the real Ginger (domain 11).

    ros2 launch ddu_ur10_bringup sim.launch.py               (first: the simulated robot)
    ros2 launch ddu_ur10_moveit_config moveit.launch.py

Same as ur_moveit_config's ur_moveit.launch.py (without Servo), with our SRDF (gripper group "egh_gripper",
end effector "egh", states open/half/closed), our controller list (adds egh_gripper_controller) and joint limits
(adds the jaws). The kinematics and planners stay ur_moveit_config's. The robot model comes from
/robot_description (the driver's robot_state_publisher), so the real Ginger's calibrated model works too.
Arguments for the real robot (real/scripts/start_gamepad_real.sh uses them):
  rviz_config:=<file>             e.g. real/config/ginger_real.rviz (dark red background)
  velocity_scaling:=0.02          MoveIt's default velocity / acceleration scaling (stock 0.1)
  acceleration_scaling:=0.05
  controllers_file:=<file>        e.g. real/config/ginger_moveit_controllers.yaml (no gripper controller)
"""
import os

from ament_index_python.packages import get_package_share_directory
from launch import LaunchDescription
from launch.actions import DeclareLaunchArgument, OpaqueFunction, RegisterEventHandler
from launch.conditions import IfCondition
from launch.event_handlers import OnProcessExit
from launch.substitutions import LaunchConfiguration
from launch_ros.actions import Node
from moveit_configs_utils import MoveItConfigsBuilder


def launch_setup(context):
    here = get_package_share_directory("ddu_ur10_moveit_config")
    arg = lambda name: LaunchConfiguration(name).perform(context)  # noqa: E731
    moveit_config = (
        MoveItConfigsBuilder(robot_name="ur", package_name="ur_moveit_config")
        .robot_description_semantic(os.path.join(here, "srdf", "ur10_egh.srdf.xacro"), {"name": "ur10"})
        .joint_limits(os.path.join(here, "config", "joint_limits.yaml"))
        .trajectory_execution(arg("controllers_file"))
        .to_moveit_configs()
    )
    warehouse_ros_config = {
        "warehouse_plugin": "warehouse_ros_sqlite::DatabaseConnection",
        "warehouse_host": os.path.expanduser("~/.ros/warehouse_ros.sqlite"),
    }
    scaling = {
        "robot_description_planning.default_velocity_scaling_factor": float(arg("velocity_scaling")),
        "robot_description_planning.default_acceleration_scaling_factor": float(arg("acceleration_scaling")),
    }
    # OMPL checks a motion for collisions every (fraction x size of the joint space). Six joints of +-360 deg make a
    # joint space of 30.8 rad, so MoveIt's default fraction 0.01 checks every 0.3 rad (17 deg): paths cut through
    # obstacles between two checks, and MoveIt's final check then refuses the plan. 0.001: every 0.03 rad (1.8 deg).
    ompl_checks = {"ompl.ur_manipulator.longest_valid_segment_fraction": 0.001}

    # MoveIt reads the robot model from /robot_description, so wait for the robot (its driver) first.
    wait_robot_description = Node(
        package="ur_robot_driver", executable="wait_for_robot_description", output="screen"
    )
    move_group = Node(
        package="moveit_ros_move_group",
        executable="move_group",
        output="screen",
        parameters=[
            moveit_config.to_dict(),
            warehouse_ros_config,
            scaling,
            ompl_checks,
            {"use_sim_time": False, "publish_robot_description_semantic": True},
        ],
    )
    rviz = Node(
        package="rviz2",
        condition=IfCondition(LaunchConfiguration("launch_rviz")),
        executable="rviz2",
        name="rviz2_moveit",
        output="log",
        arguments=["-d", arg("rviz_config")],
        parameters=[
            moveit_config.robot_description,
            moveit_config.robot_description_semantic,
            moveit_config.robot_description_kinematics,
            moveit_config.planning_pipelines,
            moveit_config.joint_limits,
            warehouse_ros_config,
            scaling,
            {"use_sim_time": False},
        ],
    )
    return [
        wait_robot_description,
        RegisterEventHandler(OnProcessExit(target_action=wait_robot_description, on_exit=[move_group, rviz])),
    ]


def generate_launch_description():
    here = get_package_share_directory("ddu_ur10_moveit_config")
    stock_rviz = os.path.join(get_package_share_directory("ur_moveit_config"), "config", "moveit.rviz")
    return LaunchDescription(
        [
            DeclareLaunchArgument("launch_rviz", default_value="true", description="Launch RViz?"),
            DeclareLaunchArgument("rviz_config", default_value=stock_rviz, description="RViz config file"),
            DeclareLaunchArgument("velocity_scaling", default_value="0.1", description="default velocity scaling"),
            DeclareLaunchArgument("acceleration_scaling", default_value="0.1",
                                  description="default acceleration scaling"),
            DeclareLaunchArgument("controllers_file",
                                  default_value=os.path.join(here, "config", "moveit_controllers.yaml"),
                                  description="MoveIt controller list"),
            OpaqueFunction(function=launch_setup),
        ]
    )
