# Defaults in play

Every tool setting, server limit and platform behaviour that affects this experiment, as it is in the baseline. Nothing
here was tuned unless a row says so.

How each value was checked:

- **probe**: observed by running the pinned tool or image, e.g. a short run, `--help` output saved in `docker/help/`,
  or a container started with the setting.
- **runtime**: reported by the running service, or read back from Docker (`docker inspect`, `docker version`).
- **source**: read in the tool's source at the pinned commit or release tag.
- **docs**: read in the official documentation; the row links the page and gives the date it was read.
- **UNVERIFIED**: taken from memory or an unofficial source and not checked yet. Every UNVERIFIED row says why.

## Versions

| Component                            | Version                                                    | Source        |
| ------------------------------------ | ---------------------------------------------------------- | ------------- |
| .NET SDK                             | 11.0.100; 11.0.101 on the host since 2026-12-12            | probe         |
| ASP.NET Core runtime (service image) | 11.0.1                                                     | probe         |
| k6                                   | 2.4.0 (commit dd9395906d)                                  | probe         |
| wrk (commit)                         | 4.2.0, `a211dd5` (2021-02-07)                              | source        |
| wrk2 (commit)                        | `44a94c1` (2019-09-24); prints `wrk 4.0.0`                 | source, probe |
| Docker Desktop                       | 4.99.0 (245822), Engine 29.9.3, API 1.56                   | runtime       |
| WSL                                  | 3.0.5.0                                                    | runtime       |
| WSL kernel                           | 6.18.58.1-microsoft-standard-WSL2                          | runtime       |
| Windows                              | Windows 10 Pro 10.0.19045.7846                             | runtime       |
| Host                                 | i7-12700KF (8 P-cores + 4 E-cores, 20 threads), 64 GB DDR5 | runtime       |
| Docker VM                            | 20 CPUs, 31.25 GiB memory (WSL defaults; no `.wslconfig`)  | runtime       |

Versions read on 2026-12-10 with `docker version`, `docker info` and `wsl --version`. Against the machine's hardware
inventory of 2026-10-29, these changed: Windows build 19045.7807 → 19045.7846, Docker Engine 29.9.2 → 29.9.3, WSL
3.0.3.0 → 3.0.5.0, kernel 6.18.54.1 → 6.18.58.1. CPU, RAM and the WSL limits are unchanged.

A Windows update in the night to 2026-12-12 replaced the host's SDK 11.0.100 (runtime 11.0.0) with 11.0.101 (runtime
11.0.1) and moved Windows to build 19045.7940. Docker, WSL, the kernel and the images stayed the same. The 24 baseline
and `docker pause` runs finished on 2026-12-11, before the update. The host's .NET only runs the scripts; the service
runs on the runtime in its image. Each run's `config.json` records the versions it ran with.

## Defaults to verify

| What                              | Expected                                                                                             | Value                                                                                                                                                                                                                        | Source               |
| --------------------------------- | ---------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------- |
| k6 version and image              | Latest stable `grafana/k6`, pinned by digest                                                         | k6 v2.4.0 (commit dd9395906d, go1.27.3), `grafana/k6:2.4.0` by digest in `docker/images.md`                                                                                                                                  | probe                |
| k6 executors                      | `constant-vus` (closed) and `constant-arrival-rate` (open) exist with these names                    | Both exist; options below                                                                                                                                                                                                    | docs, source         |
| k6 summary percentiles            | `summaryTrendStats` defaults to avg, min, med, max, p(90), p(95); p(99) and p(99.9) have to be added | Default confirmed; `p(99)`, `p(99.9)`, `p(99.99)` added with `summaryTrendStats` work                                                                                                                                        | probe, docs          |
| k6 open model when out of VUs     | Skips iterations and counts them in `dropped_iterations`, with a warning                             | Iteration dropped, not delayed; counted in `dropped_iterations`; one warning per run                                                                                                                                         | source, probe, docs  |
| k6 percentile computation         | From every sample, not a sketch                                                                      | From every sample, sorted, linear interpolation between ranks                                                                                                                                                                | source, probe        |
| wrk output                        | `--latency` prints p50, p75, p90, p99 only                                                           | Confirmed: 50%, 75%, 90%, 99%, plus the thread stats' max; no p99.9. Latency over `--timeout` (2 s) is left out of the percentiles, and the histogram is back-filled for coordinated omission before printing. Details below | source, probe        |
| wrk2 output                       | `--latency` prints a full HdrHistogram percentile spectrum, corrected from intended send times       | Confirmed; corrected latency is measured from each request's scheduled send time; `-U` also prints the uncorrected latency from the same run. Details below                                                                  | source, probe        |
| wrk2 calibration                  | The first ~10 s of a run calibrate and are left out of the results                                   | Confirmed: 10 s plus 5 ms per connection per thread, then both histograms are reset. A 15 s run at 100/s sent 1,502 requests and kept 490                                                                                    | source, probe        |
| wrk / wrk2 build                  | Builds from source on Debian with `make` (bundled LuaJIT, needs OpenSSL headers)                     | Both build on Debian trixie with GCC 14.2. wrk2 also needs the zlib headers, and its bundled LuaJIT 2.0.3 writes a broken bytecode object, worked around in its Dockerfile; see `docker/images.md`                           | probe                |
| `docker pause` on Docker Desktop  | Freezes every process in the container through the cgroup freezer; unpause resumes it                | Freezes cleanly; 20 × 1 s stalls between 977 and 1,024 ms, no failed requests or resets, over the Engine API (the CLI takes ~160 ms per call); see `docs/docker-notes.md`                                                    | probe                |
| `--cpuset-cpus` on Docker Desktop | Works, against the VM's 20 virtual CPUs                                                              | Works inside the VM: the service saturated on CPUs 4–7 at 92–93% busy and held to ~3.9 CPUs. Which physical cores the VM's CPUs run on is not controllable. Details below                                                    | probe, runtime       |
| Kestrel defaults                  | Listen backlog 512, no connection limit, HTTP/1.1 keep-alive on                                      | Confirmed: backlog 512 (the socket's `Send-Q` at runtime), no connection limit, keep-alive on with a 130 s timeout. Details below                                                                                            | probe, runtime, docs |
| .NET SDK                          | 11.0.x, pinned in `global.json`                                                                      | 11.0.100 with `rollForward` `latestPatch`, so later 11.0.1xx patches work too                                                                                                                                                | probe                |

## k6 2.4.0

Checked on 2026-12-10. `--help` output is in `docker/help/k6/`. Source links are at the `v2.4.0` tag.

| Setting                              | Value                                                                                                                                                                                                                                                                                | Source                                                                                                                                                                                                                                                                                                 |
| ------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `constant-vus` options               | `vus` (default 1), `duration` (required)                                                                                                                                                                                                                                             | docs: [constant-vus](https://grafana.com/docs/k6/latest/using-k6/scenarios/executors/constant-vus/)                                                                                                                                                                                                    |
| `constant-arrival-rate` options      | `rate` and `duration` and `preAllocatedVUs` (required), `timeUnit` (default `1s`), `maxVUs` (default: same as `preAllocatedVUs`)                                                                                                                                                     | docs: [constant-arrival-rate](https://grafana.com/docs/k6/latest/using-k6/scenarios/executors/constant-arrival-rate/)                                                                                                                                                                                  |
| No free VU at an iteration's start   | The iteration is dropped, never delayed; one `dropped_iterations` sample; if `maxVUs` is reached, one warning per run: `Insufficient VUs, reached N active VUs and cannot initialize more`. Below `maxVUs` a new VU is started in the background, and the iteration is still dropped | source: [`lib/executor/constant_arrival_rate.go`](https://github.com/grafana/k6/blob/v2.4.0/lib/executor/constant_arrival_rate.go); probe: the warning and 5 drops in a cold-start run; docs: [dropped iterations](https://grafana.com/docs/k6/latest/using-k6/scenarios/concepts/dropped-iterations/) |
| `dropped_iterations`                 | Counter of iterations not started for lack of VUs (arrival-rate executors)                                                                                                                                                                                                           | docs: [metrics reference](https://grafana.com/docs/k6/latest/using-k6/metrics/reference/)                                                                                                                                                                                                              |
| `http_req_duration`                  | Trend: `http_req_sending + http_req_waiting + http_req_receiving`; DNS and connecting are not in it. Timestamped at the end of the request. Nothing about scheduled time                                                                                                             | docs: [metrics reference](https://grafana.com/docs/k6/latest/using-k6/metrics/reference/)                                                                                                                                                                                                              |
| Percentiles (summary and thresholds) | Every sample kept in a slice, sorted, then linear interpolation at rank `p × (n − 1)`. Recomputing the same way from the JSON output matched the summary exactly at p50, p90, p99, p99.9, p99.99 and max                                                                             | source: [`metrics/sink.go`](https://github.com/grafana/k6/blob/v2.4.0/metrics/sink.go) (`TrendSink.P`); probe                                                                                                                                                                                          |
| `summaryTrendStats` default          | `avg, min, med, max, p(90), p(95)`; other percentiles as `p(N)`                                                                                                                                                                                                                      | probe: `k6 run --help`; docs: [options reference](https://grafana.com/docs/k6/latest/using-k6/k6-options/reference/)                                                                                                                                                                                   |
| Raw samples                          | `--out json=<file>`, one JSON object per line (`Metric` declarations and `Point` samples with `time`, `value` in ms, `tags`); a `.gz` file name writes it gzipped                                                                                                                    | docs: [JSON output](https://grafana.com/docs/k6/latest/results-output/real-time/json/); probe                                                                                                                                                                                                          |
| Raw output size                      | About 3.1 KB per request (13 `Point` lines per request: every `http_req_*` metric, `iterations`, `data_*` and more); gzipped about 0.1 KB. A 5-minute run at 1,000/s: about 925 MB plain, about 31 MB gzipped                                                                        | probe                                                                                                                                                                                                                                                                                                  |
| Open vs closed model                 | The docs name the closed model's problem coordinated omission, and say the arrival-rate executors decouple iteration starts from iteration duration                                                                                                                                  | docs: [open and closed models](https://grafana.com/docs/k6/latest/using-k6/scenarios/concepts/open-vs-closed/)                                                                                                                                                                                         |
| Usage report                         | On by default; `--no-usage-report` turns it off. Every run here uses it                                                                                                                                                                                                              | probe: `k6 run --help`                                                                                                                                                                                                                                                                                 |
| Image user                           | UID 12345, entrypoint `k6`                                                                                                                                                                                                                                                           | runtime: `docker image inspect`                                                                                                                                                                                                                                                                        |

### The 10-second check

`constant-arrival-rate`, 1,000/s, 10 s, `preAllocatedVUs` 100, against the service (4 CPUs), k6 on 4 other CPUs, on a
user-defined bridge network.

| Run                       | Requests | Dropped | p50       | p99      | p99.9    | Max       |
| ------------------------- | -------- | ------- | --------- | -------- | -------- | --------- |
| Service just started      | 9,996    | 5       | 700 µs    | 10.2 ms  | 93.4 ms  | 102.9 ms  |
| Same service, second run  | 10,000   | 0       | 682 µs    | 940 µs   | 3.12 ms  | 3.7 ms    |

In the first run all 106 requests over 5 ms, and all 5 drops, were in the first 30 ms: the service was cold (JIT, first
connections), about 100 requests were in flight at once, and that used up all 100 VUs. A cold service alone moves p99.9
by 30×, so every measured run needs a warm-up that is left out of the results.

### The scripts and their warm-up

`scripts/k6/closed.js` (`constant-vus`, 50 VUs, 50 ms sleep after each response), `open.js` (`constant-arrival-rate`
1,000/s, 1,500 VUs) and `open-short.js` (the same with 100 VUs). Each runs a `warmup` scenario and then a `measured`
one; the summary shows the `{scenario:measured}` numbers on their own, and the raw JSON tags every sample with its
scenario. Checked on 2026-12-10 with 10 s of warm-up and 30 s measured, against the warm service.

| Behaviour                         | Value                                                                                                                                                                                                        | Source |
| --------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------ |
| Warm-up as a different executor   | With a separate 50-VU warm-up, k6 started new VUs for the measured part (`vus_max` 100, 1,550, 150), and their first requests opened connections: `http_req_connecting` up to 48 ms, max request up to 39 ms | probe  |
| Warm-up as a copy of the scenario | The same executor and settings, `gracefulStop: 0s`: the measured part reuses the warm-up's VUs (`vus_max` 50, 1,500, 100) and its connections (`http_req_connecting` max under 1 ms)                         | probe  |
| VU order in arrival-rate          | VUs are taken in turn, so 10 s of warm-up at 1,000/s opened all 1,500 VUs' connections (1,500 requests with `http_req_connecting` > 0, all in the warm-up)                                                   | probe  |
| Summary rate                      | `http_reqs` rate in the summary is over the whole run, warm-up included (727/s and 750/s here); the measured rate is the measured count ÷ the measured duration                                              | probe  |
| Percentiles from the gzipped JSON | Recomputed for the measured scenario, equal to the summary's `{scenario:measured}` values at p99, p99.9, p99.99 and max for all three scripts                                                                | probe  |

| Script       | Measured requests | Rate    | p99     | p99.9   | Max     |
| ------------ | ----------------- | ------- | ------- | ------- | ------- |
| `closed`     | 29,082            | 969/s   | 3.12 ms | 4.94 ms | 7.93 ms |
| `open`       | 30,001            | 1,000/s | 0.87 ms | 2.31 ms | 12.8 ms |
| `open-short` | 30,000            | 1,000/s | 0.86 ms | 1.83 ms | 3.77 ms |

The closed script runs below 1,000/s by design: each VU sleeps 50 ms after a response that takes about 0.7 ms on top of
k6's own overhead, so each VU's period is about 51.6 ms.

### `open.js` through a stall

Two 1 s stalls in a 30 s measured run (`scripts/stall.cs`, first at 20 s after start, 10 s apart): frozen 975–1,018 ms.
No new connections were opened during the measured part, so the listen backlog (512) never came into play; just
before each unpause about 994 requests were in flight, and about 976 had been started while the service was frozen.
No iterations were dropped. p99 979 ms, p99.9 1.11 s, max 1.13 s, against 6.7% of the time stalled (2 s of 30).
k6's `vus` metric peaked at 177: it's sampled once a second and misses the peak.

## wrk 4.2.0 and wrk2

Read in the source at the pinned commits (`a211dd5` and `44a94c1`) on 2026-12-10.

| Setting                       | Value                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               | Source                                                                                                                                                            |
| ----------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| wrk: when latency starts      | When the request is first written to the socket (`c->start = time_us()`), and it's recorded when the last response arrives: a closed model, one request in flight per connection                                                                                                                                                                                                                                                                                                                                                    | source: [`src/wrk.c`](https://github.com/wg/wrk/blob/a211dd5a7050b1f9e8a9870b95513060e72ac4a0/src/wrk.c)                                                          |
| wrk: histogram                | One bucket per µs from 0 to `--timeout` (default 2 s). A response slower than that isn't recorded: it's counted as a timeout and left out of the percentiles                                                                                                                                                                                                                                                                                                                                                                        | source: `stats_alloc(cfg.timeout * 1000)`, `stats_record` in [`src/stats.c`](https://github.com/wg/wrk/blob/a211dd5a7050b1f9e8a9870b95513060e72ac4a0/src/stats.c) |
| wrk: correction after the run | Before printing, wrk back-fills the histogram for coordinated omission with its own average interval per connection, `runtime ÷ (requests ÷ connections)`: every recorded latency L adds copies at L − interval, L − 2 × interval and so on, down to the interval. A 1 s stall therefore adds about 1 s ÷ interval samples spread from 0 to 1 s, and with fewer connections the interval is shorter and the back-fill larger. `--latency` and the Latency line both show the corrected histogram; the uncorrected one isn't printed | source: `stats_correct` in `src/stats.c`, called from `main` in `src/wrk.c`; runtime: see "wrk's connections" below                                               |
| wrk: percentiles              | `--latency` prints 50, 75, 90 and 99 only. Nearest rank: the first value whose cumulative count reaches `round(p/100 × n + 0.5)`                                                                                                                                                                                                                                                                                                                                                                                                    | source: `print_stats_latency`, `stats_percentile`                                                                                                                 |
| wrk2: schedule                | Each connection sends on its own fixed timetable at `rate ÷ threads ÷ connections`, one request in flight at a time. A connection that has fallen behind catches up at 2× its rate, so after a stall the missed requests are sent at up to 2× the total rate, not all at once                                                                                                                                                                                                                                                       | source: [`src/wrk.c`](https://github.com/giltene/wrk2/blob/44a94c17d8e6a0bac8559b53da76848e430cb7a7/src/wrk.c) `usec_to_next_send`, `catch_up_throughput`         |
| wrk2: corrected latency       | `now − (thread_start + completed ÷ throughput)`: from when the timetable said the request should be sent, not from when it was sent. Recorded in an HdrHistogram (1 µs to 24 h, 3 significant digits) and printed by `--latency`                                                                                                                                                                                                                                                                                                    | source: `response_complete`, `hdr_init(1, MAX_LATENCY, 3, …)`                                                                                                     |
| wrk2: uncorrected latency     | From the actual send, in a second histogram printed with `-U`; the closed-model view of the same run                                                                                                                                                                                                                                                                                                                                                                                                                                | source: `u_latency_histogram`                                                                                                                                     |
| wrk2: calibration             | Each thread calibrates for `CALIBRATE_DELAY_MS` (10,000) + 5 ms × its connections, then resets both histograms. With 50 connections on 4 threads, about 10.06 s                                                                                                                                                                                                                                                                                                                                                                     | source: `calibrate`, `CALIBRATE_DELAY_MS` in `src/wrk.h`; probe                                                                                                   |
| wrk2: timeouts                | Counted every 2 s for connections with a request older than `--timeout` (2 s), but the requests stay in the histograms                                                                                                                                                                                                                                                                                                                                                                                                              | source: `check_timeouts`                                                                                                                                          |
| wrk2: printed spectrum        | `--latency` prints 50% to 100% and the full spectrum from `hdr_percentiles_print` with 5 ticks per half-distance; there are no raw samples, so the spectrum is what the analysis reads                                                                                                                                                                                                                                                                                                                                              | source: `print_hdr_latency`                                                                                                                                       |

### wrk's connections

wrk runs with the fewest connections that get close to 1,000 requests/s. Measured on 2026-12-11 with the service on
CPUs 4–7 and wrk on 8–11, 10 s each after a 5 s warm-up: 1 connection gives 1,770 requests/s (p50 553 µs), 2 give
3,601. So wrk runs with 1 thread and 1 connection, at about 1,700 requests/s, and its rate is recorded, not set.

The back-fill shows in a 1-minute run with two 1 s stalls: 101,049 requests at 1,684/s, so an interval of about
594 µs and about 1,680 synthetic samples per stall. wrk printed p99 690.9 ms; the top 1% of about 104,400 samples is
the top 31% of the 3,360 synthetic ones, about 0.69 s. Without the back-fill, two slow requests out of 101,049 wouldn't
reach p99. So wrk 4.2.0 is not a plain closed-model measurement: its percentiles are corrected after the fact, from
its own achieved rate.

## Kestrel (ASP.NET Core 11)

| Setting                                 | Value                                                                                                     | Source                                                                                                                                                                                                                         |
| --------------------------------------- | --------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `SocketTransportOptions.Backlog`        | 512 pending connections                                                                                   | probe: `new SocketTransportOptions()` on runtime 11.0.0; docs: [Backlog](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.server.kestrel.transport.sockets.sockettransportoptions.backlog)                    |
| Effective backlog in the service        | 512: `ss -ltn` shows `Send-Q` 512 on `*:8080`; `net.core.somaxconn` is 4096, so it doesn't cap it         | runtime: `ss` (iproute2 6.15.0) in a container sharing the service's network namespace                                                                                                                                         |
| `MaxConcurrentConnections`              | null (no limit); `MaxConcurrentUpgradedConnections` also null                                             | probe; docs: [MaxConcurrentConnections](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserverlimits.maxconcurrentconnections)                                                    |
| HTTP/1.1 keep-alive                     | On: one curl connection carried 120,185 requests. `KeepAliveTimeout` is 130 s                             | runtime: the stall check in `docs/docker-notes.md`; probe; docs: [KeepAliveTimeout](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserverlimits.keepalivetimeout)                |
| `RequestHeadersTimeout`                 | 30 s                                                                                                      | probe; docs: [Kestrel options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options)                                                                                                             |
| Min request body and response data rate | 240 B/s with a 5 s grace period                                                                           | probe; docs: [Kestrel options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options)                                                                                                             |
| `SocketTransportOptions`, other         | `IOQueueCount` 16, `NoDelay` true                                                                         | probe                                                                                                                                                                                                                          |

Docs read on 2026-12-10. The probe ran on runtime 11.0.0 (the local SDK); the service image runs 11.0.1, and the
runtime backlog matches.

A 1 s stall at 1,000 requests/s doesn't reach the backlog when connections are reused. It could when a load tool opens
new connections during a stall: the kernel queues up to 512 handshaken connections for a frozen Kestrel, and past that
new connections wait for SYN retransmits.

## `--cpuset-cpus` on Docker Desktop

Checked on 2026-12-10. The service ran with `--cpuset-cpus 4-7`; wrk with `--cpuset-cpus 8-11`, 4 threads and 32
connections for 10 s, saturating it (7,668 requests/s).

| What                                  | Value                                                                                                                                                                                                                     | Source                                        |
| ------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------- |
| CPUs seen in the container            | `nproc` 4, `cpuset.cpus.effective` 4-7, `cpu.max` unlimited; `/proc/cpuinfo` still lists all 20                                                                                                                           | runtime                                       |
| Busy time per VM CPU over the window  | 4–7: 92–93%; 0–3 and 8–11: 1–4%; 12–19: 0%                                                                                                                                                                                | probe: `/proc/stat` before and after          |
| Service CPU over the window           | 39.4 CPU-seconds in about 10 s, so it was held to its 4 CPUs                                                                                                                                                              | probe: the cgroup's `usage_usec`              |
| VM CPUs to physical cores             | Not controllable: Hyper-V schedules the VM's 20 virtual CPUs on any of the host's threads, P-cores or E-cores, and Windows 10 doesn't schedule well for hybrid CPUs. The baseline runs measure how much noise that leaves | UNVERIFIED: not observable from inside the VM |

## How the analysis reads each tool

`tools/analyse.cs` computes every percentile with one rule, nearest rank: the smallest value with at least
⌈p × n⌉ samples at or below it. What it reads differs by tool:

| Tool    | Source                                                                                                          | Kind                                       | Own report compared against                                           |
| ------- | --------------------------------------------------------------------------------------------------------------- | ------------------------------------------ | --------------------------------------------------------------------- |
| k6      | `k6-raw.json.gz`: every `http_req_duration` point tagged `scenario:measured`                                    | raw samples                                | `k6-summary.json`, `http_req_duration{scenario:measured}`             |
| wrk     | `wrk-histogram.csv`, written by `scripts/wrk/histogram.lua` from wrk's `done()` hook                            | exact histogram, 1 µs buckets, back-filled | the four `--latency` percentiles and the Latency line's max           |
| wrk2    | the two "Detailed Percentile spectrum" blocks in its stdout: corrected (the tool's view) and uncorrected (`-U`) | spectrum: rows at set percentiles          | the corrected `Latency Distribution` block                            |
| service | `server-latencies.csv`, rows whose start falls in the measured window                                           | raw samples                                | none                                                                  |

k6 stamps each sample with the time its response ended: in a 1-minute run with stalls, the slow samples' times fall
within 10 ms before the unpause call returns. So a request's start is that time minus its duration, and the timeline
places requests by start. The measured window starts at the runner's `measuredStartUnixNs`, which for k6 is estimated
from the resume call, so a few requests at its edges can fall outside it (4 of 60,001 in the `k6-open` run).

The expected open-model percentile uses the actual stalls: a request arriving t ms into a stall of length L waits
L − t, so P(latency > x) = Σ max(0, L − x) ÷ measured duration, solved for x. It's computed twice, from the shortest
and the longest each stall can have been frozen (`stalls.csv`), with the midpoint between them. It leaves out the
baseline latency and the drain after the unpause.

### Recomputed against each tool's own report

On the 1-minute `pause` runs, 2026-12-11:

| Run             | Largest difference | Where, and why                                                                                                                                                                                                                        |
| --------------- | ------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `k6-closed`     | 0.00%              | Same samples; k6 interpolates between ranks (rank p × (n − 1)), which only shows where samples are sparse                                                                                                                             |
| `k6-open`       | 0.00%              | As above                                                                                                                                                                                                                              |
| `k6-open-short` | 0.16%, p99.99      | Interpolation against nearest rank, 6 samples into the tail                                                                                                                                                                           |
| `wrk`           | 0.50%, max         | wrk prints the max as `1.00s`; the histogram's max is 1,004.956 ms. Its four percentiles match to the µs                                                                                                                              |
| `wrk2`          | 0.53%, p99         | wrk2 computes from its full HdrHistogram; the printed spectrum has rows at 98.906% and 99.063% only, 42 ms apart in the stall's tail. Between rows the value is estimated linearly by count; taking the upper row instead gave +1.78% |

wrk2's printed percentiles are also rounded to two decimals in their unit (`1.00s`, `1.01s`), which accounts for the
0.35–0.39% at p99.99 and the max.
