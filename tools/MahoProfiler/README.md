# MahoProfiler

Lightweight, zero-extra-dependency in-process profiler for the Maho compiler.

## Usage

```bash
# Summary of all projects in Samples/TestStd
dotnet run -c Release --project tools/MahoProfiler

# Detailed GCAllocationTick types + top stages for a single project
dotnet run -c Release --project tools/MahoProfiler -- --project=Std.Core --top=20

# Detailed output for every project
dotnet run -c Release --project tools/MahoProfiler -- --all-details

# Pure wall-time run (no per-stage timers, no allocation event listener)
dotnet run -c Release --project tools/MahoProfiler -- --no-profile --no-alloc-events --repeat=3
```

## Optional External Tools

For full call-stack CPU and allocation flamegraphs on Linux/macOS/Windows without touching repo code:

```bash
# CPU + GC allocation sampling traces (.nettrace -> open in speedscope.app or PerfView)
dotnet tool install -g dotnet-trace

# Live GC / allocation rate / CPU / thread-pool counters
dotnet tool install -g dotnet-counters

# Capture CPU trace of MahoProfiler or maho-server
dotnet-trace collect --format Speedscope -- dotnet run -c Release --project tools/MahoProfiler -- --no-alloc-events

# Capture GC allocation call stacks (view in speedscope or PerfView)
dotnet-trace collect --profile gc-verbose -- dotnet run -c Release --project tools/MahoProfiler -- --no-alloc-events
```

