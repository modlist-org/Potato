# PR 22 desktop rendering checks

Unity 6000.3.25f1 built the desktop shader bundles. OpenGL Core uses the
GLSL filter pack; Vulkan, Metal and Direct3D 11 use the two HLSL Movie Blur
passes. The special decoration variants also use the shared HLSL on OpenGL.
Their GPU tests now check a partial quad and slot 259 on the second atlas row.

Linux `decogpu45` passed with `-force-glcore` and `-force-vulkan` in isolated
players without the private chart. Each run matched the stock decoration
renderer in 192 frames and 400 occlusion frames. All 27 filter combinations
and the full motion blur passed. The 2,000 random chains per API matched RGB
and effect state; alpha still differed. Vulkan retained the stock path for
the separate zero-radius Movie blur shortcut.

The optional two-direction Movie Blur measured a maximum channel difference
of 3/255 on both APIs in the four-radius self-test (limit 4/255). This is
not a bound for all images. It is off by default.
The random-chain checks used these defaults. Performance
was not measured. Windows D3D11/Vulkan and macOS Metal were compiled only.

Release and `tests/run.sh` passed with `SeedbeanChart=none QuartzFixture=none`.
The private chart and companion-mod checks remain unverified.
