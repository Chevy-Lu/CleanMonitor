# CleanMonitor

by Chevy-Lu — a frameless Windows hardware dashboard built with WPF on .NET 9.

Live CPU / GPU / RAM gauges with four stat tiles (CPU power, CPU clock, GPU
memory, memory used), dark and light themes, resize restraints, a maximized
layout that spreads and shrinks the elements, and an in-app permission modal
that grants the administrator access the hardware sensors need.

## Requirements

- Windows 10/11 x64
- [.NET 9 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/9.0)

## Download

Grab `CleanMonitor-v1.0.0-win-x64.zip` from [Releases](../../releases), unzip
anywhere and run `CleanMonitor.exe`. The whole folder must stay together —
the exe loads its dependency dlls from its own directory.

## Build from source

```bash
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

The result is a framework-dependent folder (~5 MB). Sensors come from
LibreHardwareMonitorLib (kernel driver, needs administrator access) plus
`nvidia-smi` for the GPU; without the grant the gauges read `--`.

## Layout

- `MainWindow.xaml` / `MainWindow.xaml.cs` — window, chrome buttons, gauges, tiles, permission modal
- `Hardware.cs` — sensor polling (LHM + nvidia-smi), snapshots, logging
- `App.xaml` / `App.xaml.cs` — theme brushes, startup elevation decision, crash logging
- `dev/` — browser sandbox for fast UI iteration (port 8123)