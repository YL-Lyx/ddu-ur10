"""DDU-UR10-ROS2, profile "sim": simulated UR10 + EGH, MoveIt (no RViz) and rosbridge for the Grasshopper plugin.

    ros2 launch ddu_ur10_ros2 sim.launch.py [port:=9090] [address:=127.0.0.1] [rviz:=false]

Normally started by `ddu-ur10-ros2 start sim` (the plugin runs it with wsl.exe), which also sets ROS_DOMAIN_ID and
keeps DDS on this machine (ROS_AUTOMATIC_DISCOVERY_RANGE=LOCALHOST).

Parts:
  ddu_ur10_bringup/sim.launch.py           ur_robot_driver with mock hardware: /joint_states, controllers
  ddu_ur10_moveit_config/moveit.launch.py  move_group: /compute_ik, /compute_fk, /plan_kinematic_path, ...
  rosbridge_server (WebSocket, JSON)       what the plugin connects to: ws://127.0.0.1:<port>
  ddu_moveit_relay                         MoveIt's asking services over two topics, with clients kept open
                                           (rosbridge makes a new one per call); see scripts/ddu_moveit_relay
"""
from launch import LaunchDescription
from launch.actions import DeclareLaunchArgument, IncludeLaunchDescription
from launch.launch_description_sources import AnyLaunchDescriptionSource, PythonLaunchDescriptionSource
from launch.substitutions import LaunchConfiguration, PathJoinSubstitution
from launch_ros.actions import Node
from launch_ros.substitutions import FindPackageShare


def generate_launch_description():
    robot = IncludeLaunchDescription(
        PythonLaunchDescriptionSource(
            PathJoinSubstitution([FindPackageShare("ddu_ur10_bringup"), "launch", "sim.launch.py"])
        ),
        launch_arguments={"launch_rviz": "false"}.items(),
    )
    moveit = IncludeLaunchDescription(
        PythonLaunchDescriptionSource(
            PathJoinSubstitution([FindPackageShare("ddu_ur10_moveit_config"), "launch", "moveit.launch.py"])
        ),
        launch_arguments={"launch_rviz": LaunchConfiguration("rviz")}.items(),
    )
    bridge = IncludeLaunchDescription(
        AnyLaunchDescriptionSource(
            PathJoinSubstitution([FindPackageShare("rosbridge_server"), "launch", "rosbridge_websocket_launch.xml"])
        ),
        launch_arguments={"port": LaunchConfiguration("port"), "address": LaunchConfiguration("address")}.items(),
    )
    relay = Node(package="ddu_ur10_ros2", executable="ddu_moveit_relay", output="screen")
    return LaunchDescription(
        [
            DeclareLaunchArgument("port", default_value="9090", description="rosbridge WebSocket port"),
            DeclareLaunchArgument("address", default_value="127.0.0.1",
                                  description="rosbridge listen address (127.0.0.1: only this PC)"),
            DeclareLaunchArgument("rviz", default_value="false", description="also open RViz (needs WSLg)"),
            robot,
            moveit,
            bridge,
            relay,
        ]
    )
