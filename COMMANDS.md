# Commands for the measured runs

Every command runs in PowerShell from the repo root. Each block runs its runs one after another and stops at the
first one that fails; a run that's stopped with Ctrl+C unpauses and removes its containers on the way out.

A run takes about 5.5 minutes: 10 s of warm-up, 5 minutes measured, and container start and clean-up (wrk2 adds about
10 s of calibration). Nothing else should run on the machine meanwhile, and it shouldn't sleep.

## Before each session

Docker Desktop is running, and the working tree is committed, so `config.json` records a commit that has the code that
ran (`tools/check.cs` warns otherwise):

```powershell
docker version --format '{{.Server.Version}}'
```

```powershell
git status --short
```

The images exist. If `docker images` doesn't list all four, build the missing ones; the pulled images are fetched by digest on
first use:

```powershell
docker images --format '{{.Repository}} {{.ID}}' load-tester-lying-*
```

```powershell
docker build -f src/Service/Dockerfile -t load-tester-lying-service .
```

```powershell
docker build -f src/Service/Dockerfile -t load-tester-lying-service-lock .
```

```powershell
docker build -t load-tester-lying-wrk docker/wrk
```

```powershell
docker build -t load-tester-lying-wrk2 docker/wrk2
```

## Baseline runs, no stall

3 runs of each tool, about 66 minutes. The runs go round the tools in turn, so drift over the session spreads across
all of them instead of landing on one.

```powershell
$results = 'results'; $duration = 300; $runs = 1..3; $tools = 'k6-closed', 'k6-open', 'wrk', 'wrk2'
foreach ($run in $runs) {
    foreach ($tool in $tools) {
        dotnet run scripts/run.cs -- --tool $tool --stall none --run $run --duration-s $duration --results $results
        if ($LASTEXITCODE -ne 0) { throw "Run failed: $tool, run $run" }
    }
}
```

Analyse and check them:

```powershell
$dirs = (Get-ChildItem $results -Directory -Filter '*-none-*').FullName; dotnet run tools/analyse.cs -- $dirs; dotnet run tools/check.cs -- $dirs
```

Every line should start with `OK`: all files there, every process exited with 0, no stalls, and the rate within 5%
of 1,000/s for k6-open and wrk2 and of 969/s for k6-closed (wrk has no target rate; about 1,700/s is normal).

Then compare the 3 runs of each tool. If a tool's p99.9 differs by more than 2× between its runs, the baseline is too
noisy to compare against; look into it before the stall runs.

```powershell
Get-ChildItem $results -Directory -Filter '*-none-*' | ForEach-Object { $s = Get-Content (Join-Path $_.FullName 'summary.json') | ConvertFrom-Json; [pscustomobject]@{ Run = $_.Name; P99 = $s.sources.tool.p99; P999 = $s.sources.tool.'p99.9'; ServiceP99 = $s.sources.service.p99; PerSecond = $s.requests.perSecond } } | Format-Table -AutoSize
```

## Stall runs, `docker pause`

3 runs of each tool with a 1 s pause every 30 s, the first 15 s into the measured part: 10 stalls per run, about 66
minutes.

```powershell
$results = 'results'; $duration = 300; $runs = 1..3; $tools = 'k6-closed', 'k6-open', 'wrk', 'wrk2'
foreach ($run in $runs) {
    foreach ($tool in $tools) {
        dotnet run scripts/run.cs -- --tool $tool --stall pause --run $run --duration-s $duration --results $results
        if ($LASTEXITCODE -ne 0) { throw "Run failed: $tool, run $run" }
    }
}
```

```powershell
$dirs = (Get-ChildItem $results -Directory -Filter '*-pause-*').FullName; dotnet run tools/analyse.cs -- $dirs; dotnet run tools/check.cs -- $dirs
```

Every line should start with `OK` and show `10/10 stalls`. The rate targets are the same, except k6-closed's, which
is 937/s with the stall.

```powershell
Get-ChildItem $results -Directory -Filter '*-pause-*' | ForEach-Object { $s = Get-Content (Join-Path $_.FullName 'summary.json') | ConvertFrom-Json; [pscustomobject]@{ Run = $_.Name; P99 = $s.sources.tool.p99; P999 = $s.sources.tool.'p99.9'; ExpectedP99 = $s.expectedOpenModel.p99.mid; ServiceP99 = $s.sources.service.p99; Stalls = $s.stalls.count } } | Format-Table -AutoSize
```

## k6 open with too few VUs

3 runs of `k6-open-short` (100 VUs) with the stall, about 17 minutes. Run after the stall runs, so the stall runs'
directories stay in their own batch.

```powershell
$results = 'results'; $duration = 300; $runs = 1..3
foreach ($run in $runs) {
    dotnet run scripts/run.cs -- --tool k6-open-short --stall pause --run $run --duration-s $duration --results $results
    if ($LASTEXITCODE -ne 0) { throw "Run failed: k6-open-short, run $run" }
}
```

```powershell
$dirs = (Get-ChildItem $results -Directory -Filter 'k6-open-short-pause-*').FullName; dotnet run tools/analyse.cs -- $dirs; dotnet run tools/check.cs -- $dirs
```

Every line should start with `OK` and show the dropped iterations: about 900 per stall, so about 9,000 per run. The
rate check counts sent and dropped together, so it stays within 5% of 1,000/s.

## In-process stall

The service keeps running, but every request waits inside it for 1 s every 30 s, like requests waiting for a lock. Its
own latency log covers that wait, unlike with `docker pause`. 3 runs each of k6-closed and k6-open, about 32 minutes.
Uses the `load-tester-lying-service-lock` image.

```powershell
$results = 'results'; $duration = 300; $runs = 1..3; $tools = 'k6-closed', 'k6-open'
foreach ($run in $runs) {
    foreach ($tool in $tools) {
        dotnet run scripts/run.cs -- --tool $tool --stall lock --run $run --duration-s $duration --results $results
        if ($LASTEXITCODE -ne 0) { throw "Run failed: $tool, run $run" }
    }
}
```

```powershell
$dirs = (Get-ChildItem $results -Directory -Filter '*-lock-*').FullName; dotnet run tools/analyse.cs -- $dirs; dotnet run tools/check.cs -- $dirs
```

Every line should start with `OK` and show `10/10 stalls`.

## Comparison across runs

After any batch, once its runs are analysed. Rebuilds `results/comparison/summary.json` from every run directory in
`results`: per tool and stall variant, the tool's p99 and p99.9, the service's from the same runs, the expected values
and the requests not sent per stall. Prints one line per group.

```powershell
$results = 'results'; dotnet run tools/compare.cs -- $results
```
