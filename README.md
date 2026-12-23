# HyperPlot

[日本語](README.ja.md)

A plotting library for C# / .NET 10, under development. It aims at three things:

- **NativeAOT**: the core, the grammar, and the renderer have zero trim / AOT warnings.
- **Billion-point data at interactive speed**: zoom and pan 1e9-point series and scatter plots at 60 fps. Indexes are built once off the frame path: chunk statistics, min/max LOD pyramids with M4 extraction, Morton-ordered tiles, and density tiles. Each frame does work bounded by the screen, not by the data.
- **A Grammar of Graphics with rich interaction**: layers, scales, coordinates, facets, guides, selections, and linked views. The API is typed C#.

Rendering calls Direct3D 11 directly on Windows. Hosts come in this order: WPF, then XylemUI, then the v1 release, then Avalonia.

> Status: pre-alpha. The design is fixed in `docs/`, and the first implementation rows are in progress. The API will change.

## Documents

| What | Where |
| --- | --- |
| Requirements (Japanese) | [docs/requirements.ja.md](docs/requirements.ja.md) |
| Design (Japanese) | [docs/design.ja.md](docs/design.ja.md) |
| Rejected alternatives | [docs/design-decisions.md](docs/design-decisions.md) |
| Roadmap | [docs/roadmap.md](docs/roadmap.md) |
| Conventions | [docs/conventions.md](docs/conventions.md) |
| Contributing | [CONTRIBUTING.md](CONTRIBUTING.md) |

## Build

Requires the .NET 10 SDK. A NativeAOT publish on Windows also needs MSVC (the Visual Studio "Desktop development with C++" workload).

```powershell
./build.ps1
```

### An application of your own

A NativeAOT publish targets every x64 CPU by default. To target the CPU of the machine that publishes, pass `-p:IlcInstructionSet=native`; the program may then not start on an older CPU. The one figure measured so far is the build of the index of a layer with many elements: with 1e7 elements on one worker of an Intel Core i5-13400F, the build with `native` and 256-bit loops ran at 1.34 times the speed of the default build for rectangles and 1.56 times for bars ([record](docs/benchmarks/r3e3-element-index.md), in Japanese). The library now ships 128-bit loops, so the gain of its present version is not measured.

## License

[MIT](LICENSE)
