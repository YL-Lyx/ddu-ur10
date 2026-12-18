cmake_minimum_required(VERSION 3.8)
project(ddu_ur10_ros2)

find_package(ament_cmake REQUIRED)

install(DIRECTORY launch DESTINATION share/${PROJECT_NAME})
install(PROGRAMS scripts/ddu_moveit_relay DESTINATION lib/${PROJECT_NAME})

ament_package()
