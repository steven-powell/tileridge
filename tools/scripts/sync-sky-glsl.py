"""Regenerates src/TileRidge.Vulkan/Shaders/sky.glsl from SkyShaders.Common.

Vulkan compiles its shaders from files, so the scattering function exists twice: once as a C#
string that OpenGL and WebGL build their shaders from, once as GLSL on disk. SkyShadersTests
asserts the two are the same text. Run this after changing SkyShaders.Common, then rebuild the
SPIR-V with src/TileRidge.Vulkan/Shaders/compile.cmd.
"""
import pathlib
import re
import sys

root = pathlib.Path(__file__).resolve().parents[2]
source = root / "src" / "TileRidge.Core" / "Rendering" / "SkyShaders.cs"
target = root / "src" / "TileRidge.Vulkan" / "Shaders" / "sky.glsl"

text = source.read_text(encoding="utf-8").replace("\r\n", "\n")
match = re.search(r'public const string Common = """\n(.*?)\n        """;', text, re.S)
if not match:
    sys.exit("could not find SkyShaders.Common in " + str(source))

# A C# raw string literal has the indentation of its closing delimiter removed by the compiler,
# and the test compares against the value the compiler produces. Do the same here.
lines = [line[8:] if line.startswith("        ") else line for line in match.group(1).split("\n")]

header = (
    "// Generated from SkyShaders.Common in src/TileRidge.Core/Rendering/SkyShaders.cs.\n"
    "// Do not edit here: SkyShadersTests asserts the two are the same text, so that the sky\n"
    "// Vulkan draws and the sky OpenGL draws cannot drift apart without a test saying so.\n"
    "// Regenerate with: python tools/scripts/sync-sky-glsl.py\n"
)
target.write_bytes((header + "\n".join(lines) + "\n").replace("\n", "\r\n").encode("utf-8"))
print(f"wrote {target} ({len(lines)} lines)")
