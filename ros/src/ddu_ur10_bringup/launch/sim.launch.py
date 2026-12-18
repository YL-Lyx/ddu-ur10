"""Simulated UR10 + SCHUNK EGH (mock hardware, ROS domain 0): driver, controllers, robot_state_publisher.

    ros2 launch ddu_ur10_bringup sim.launch.py
    ros2 launch ddu_ur10_moveit_config moveit.launch.py      (second terminal: MoveIt + RViz)

This is ur_robot_driver's ur_control.launch.py with our model (UR10 + EGH) and controllers file
(the stock UR controllers + egh_gripper_controller), plus a spawner for the gripper controller.
"""
from launch import LaunchDescription
from launch.actions import DeclareLaunchArgument, IncludeLaunchDescription
from launch.launch_description_sources import PythonLaunchDescriptionSource
from launch.substitutions import LaunchConfiguration, PathJoinSubstitution
from launch_ros.actions import Node
from launch_ros.substitutions import FindPackageShare


def generate_launch_description():
    driver = IncludeLaunchDescription(
        PythonLaunchDescriptionSource(
            PathJoinSubstitution([FindPackageShare("ur_robot_driver"), "launch", "ur_control.launch.py"])
        ),
        launch_arguments={
            "ur_type": "ur10",
            "robot_ip": "192.0.2.1",  # not used with mock hardware (a test address nothing answers on)
            "use_mock_hardware": "true",
            "launch_rviz": LaunchConfiguration("launch_rviz"),
            "launch_dashboard_client": "false",
            "description_file": PathJoinSubstitution(
                [FindPackageShare("ddu_ur10_description"), "urdf", "ur10_egh.urdf.xacro"]
            ),
            "controllers_file": PathJoinSubstitution(
                [FindPackageShare("ddu_ur10_bringup"), "config", "ur10_egh_controllers.yaml"]
            ),
        }.items(),
    )
    gripper_spawner = Node(
        package="controller_manager",
        executable="spawner",
        arguments=["egh_gripper_controller", "--controller-manager", "/controller_manager"],
        output="screen",
    )
    return LaunchDescription(
        [
            DeclareLaunchArgument(
                "launch_rviz", default_value="false", description="RViz without MoveIt (moveit.launch.py has its own)"
            ),
            driver,
            gripper_spawner,
        ]
    )
