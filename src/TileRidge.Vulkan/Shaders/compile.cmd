@echo off
REM Regenerates the .spv files beside the .glsl sources. The compiled modules are committed so a
REM clone builds without the Vulkan SDK; this script is only needed when a shader changes.
REM Pass the SDK bin directory as the first argument, or let it find the newest installed one.
setlocal
set BIN=%~1
if "%BIN%"=="" for /f "delims=" %%d in ('dir /b /ad /o-n "C:\VulkanSDK" 2^>nul') do (
  set BIN=C:\VulkanSDK\%%d\Bin
  goto :found
)
:found
if not exist "%BIN%\glslc.exe" (
  echo Could not find glslc.exe. Install the Vulkan SDK or pass its Bin directory.
  exit /b 1
)
for %%f in (tile.vert tile.frag scene.vert scene.frag weather.vert weather.frag sky.vert sky.frag) do (
  echo Compiling %%f
  "%BIN%\glslc.exe" --target-env=vulkan1.3 -O -o "%~dp0%%f.spv" "%~dp0%%f" || exit /b 1
  "%BIN%\spirv-val.exe" "%~dp0%%f.spv" || exit /b 1
)

rem The ray query variants. A module that declares ray query cannot be loaded by a device
rem without the feature, so each shader that traces has two, and the pipeline picks one.
for %%f in (tile.frag scene.frag) do (
  echo Compiling %%f with ray query
  "%BIN%\glslc.exe" --target-env=vulkan1.3 -DRAY_QUERY -O -o "%~dp0%%~nf_rt%%~xf.spv" "%~dp0%%f" || exit /b 1
  "%BIN%\spirv-val.exe" "%~dp0%%~nf_rt%%~xf.spv" || exit /b 1
)
echo Done.
