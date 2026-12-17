#!/bin/bash
# Turns a fresh Ubuntu 24.04 WSL image into DDU-UR10-ROS2. Runs as root inside the temporary build distro;
# build.ps1 starts it:  provision.sh <version> <path of the repo's ros/ folder>
set -eo pipefail

VERSION=${1:?version}
SRC=${2:?path of ros/}
export DEBIAN_FRONTEND=noninteractive
step() { echo; echo "=== $(date -u +%H:%M:%S) $*"; }

step "Base system"
apt-get update
apt-get -y upgrade
apt-get install -y --no-install-recommends ca-certificates curl locales sudo
locale-gen en_US.UTF-8
update-locale LANG=en_US.UTF-8

step "ROS 2 apt source (ros-infrastructure/ros-apt-source, latest release)"
ROS_APT_SOURCE_VERSION=$(curl -fsSL https://api.github.com/repos/ros-infrastructure/ros-apt-source/releases/latest \
    | grep -F '"tag_name"' | awk -F'"' '{print $4}')
echo "ros-apt-source $ROS_APT_SOURCE_VERSION"
curl -fsSL -o /tmp/ros2-apt-source.deb \
    "https://github.com/ros-infrastructure/ros-apt-source/releases/download/${ROS_APT_SOURCE_VERSION}/ros2-apt-source_${ROS_APT_SOURCE_VERSION}.noble_all.deb"
apt-get install -y /tmp/ros2-apt-source.deb
apt-get update

step "ROS 2 Jazzy, MoveIt 2, UR driver and MoveIt config, rosbridge, build tools"
apt-get install -y --no-install-recommends \
    ros-jazzy-ros-base \
    ros-dev-tools \
    ros-jazzy-ur-robot-driver \
    ros-jazzy-ur-moveit-config \
    ros-jazzy-moveit-ros-move-group \
    ros-jazzy-moveit-planners \
    ros-jazzy-moveit-kinematics \
    ros-jazzy-moveit-simple-controller-manager \
    ros-jazzy-moveit-configs-utils \
    ros-jazzy-rosbridge-suite \
    ros-jazzy-launch-xml \
    ros-jazzy-xacro

step "DDU packages (ddu_ur10_description, _moveit_config, _bringup, _ros2) -> /opt/ddu_ur10_ros2"
rm -rf /opt/ddu_ur10_ros2
mkdir -p /opt/ddu_ur10_ros2
cp -r "$SRC/src" /opt/ddu_ur10_ros2/src
cd /opt/ddu_ur10_ros2
# shellcheck disable=SC1091
source /opt/ros/jazzy/setup.bash
colcon build --merge-install --event-handlers console_cohesion+
rm -rf build log

step "User ddu, WSL settings, ddu-ur10-ros2 command"
id ddu >/dev/null 2>&1 || useradd -m -s /bin/bash -u 1000 ddu
# Passwordless sudo: the Windows user can open a root shell anyway (wsl -u root), so a password adds nothing here.
echo "ddu ALL=(ALL) NOPASSWD:ALL" > /etc/sudoers.d/ddu
chmod 440 /etc/sudoers.d/ddu
install -m 755 "$SRC/distro/ddu-ur10-ros2" /usr/local/bin/ddu-ur10-ros2
install -m 644 "$SRC/distro/wsl.conf" /etc/wsl.conf
install -m 644 "$SRC/distro/wsl-distribution.conf" /etc/wsl-distribution.conf
mkdir -p /etc/ddu-ur10-ros2
echo "$VERSION" > /etc/ddu-ur10-ros2/version
dpkg-query -W -f '${Package} ${Version}\n' 'ros-jazzy-*' > /etc/ddu-ur10-ros2/packages.txt
grep -q "ddu_ur10_ros2" /home/ddu/.bashrc || cat >> /home/ddu/.bashrc <<'EOF'

# DDU-UR10-ROS2: ROS 2 Jazzy and the DDU packages in every shell (domain 20 = profile "sim").
source /opt/ros/jazzy/setup.bash
source /opt/ddu_ur10_ros2/install/setup.bash
export ROS_AUTOMATIC_DISCOVERY_RANGE=LOCALHOST
export ROS_DOMAIN_ID=20
EOF

step "Clean up (caches, logs, machine id)"
apt-get clean
rm -rf /var/lib/apt/lists/* /tmp/* /var/tmp/* /root/.cache /root/.bash_history
find /var/log -type f -exec truncate -s 0 {} +
: > /etc/machine-id
rm -f /var/lib/dbus/machine-id

step "Done: DDU-UR10-ROS2 $VERSION"
grep -E "^ros-jazzy-(moveit-ros-move-group|ur-robot-driver|rosbridge-server) " /etc/ddu-ur10-ros2/packages.txt
du -sh --one-file-system / 2>/dev/null | tail -1
