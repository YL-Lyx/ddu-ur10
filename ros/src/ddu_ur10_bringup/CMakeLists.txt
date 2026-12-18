cmake_minimum_required(VERSION 3.8)
project(ddu_ur10_bringup)

find_package(ament_cmake REQUIRED)

install(DIRECTORY config launch DESTINATION share/${PROJECT_NAME}
        PATTERN "*.part" EXCLUDE)

ament_package()
