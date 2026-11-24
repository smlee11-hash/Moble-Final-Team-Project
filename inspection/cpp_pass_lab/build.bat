@echo off
setlocal
where cl.exe >nul 2>&1
if errorlevel 1 (
    echo Open the Visual Studio x64 Native Tools Command Prompt and run build.bat there.
    exit /b 2
)
pushd "%~dp0" || exit /b 1
if not exist build mkdir build
pushd build || (popd & exit /b 1)
cl /nologo /std:c++17 /EHsc /W4 /c ..\pass_controller.cpp || goto :failed
cl /nologo /std:c++17 /EHsc /W4 /LD ..\pass_bridge.cpp pass_controller.obj /Fe:cam1_pass.dll || goto :failed
cl /nologo /std:c++17 /EHsc /W4 ..\replay.cpp pass_controller.obj /Fe:cam1_pass_replay.exe || goto :failed
cl /nologo /std:c++17 /EHsc /W4 ..\pass_controller_test.cpp pass_controller.obj /Fe:cam1_pass_tests.exe || goto :failed
cam1_pass_tests.exe || goto :failed
popd
popd
exit /b 0

:failed
popd
popd
exit /b 1
