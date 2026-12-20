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
for %%f in (tile.vert tile.frag scene.vert scene.frag) do (
  echo Compiling %%f
  "%BIN%\glslc.exe" -O -o "%~dp0%%f.spv" "%~dp0%%f" || exit /b 1
  "%BIN%\spirv-val.exe" "%~dp0%%f.spv" || exit /b 1
)
echo Done.
