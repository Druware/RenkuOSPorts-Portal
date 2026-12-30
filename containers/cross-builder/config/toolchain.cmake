# CMake toolchain file. The tools are the shims, first in PATH.
set(CMAKE_SYSTEM_NAME Haiku)
set(CMAKE_SYSTEM_PROCESSOR @ARCH@)
set(CMAKE_C_COMPILER gcc)
set(CMAKE_CXX_COMPILER g++)
# Target files are where they are on Haiku (/boot/system and /packages lead into the sysroot); never look in the host's /usr.
set(CMAKE_FIND_ROOT_PATH /boot/system /packages)
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_PACKAGE ONLY)
# As in HaikuPorts' cmake package: finds packages in develop/lib/cmake.
set(CMAKE_SYSTEM_FRAMEWORK_PATH /boot/system/develop)
