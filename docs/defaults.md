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

| Component                            | Version                                  | Source  |
| ------------------------------------ | ---------------------------------------- | ------- |
| .NET SDK                             | 11.0.100                                 | probe   |
| ASP.NET Core runtime (service image) | 11.0.1                                   | probe   |
| k6                                   |                                          |         |
| wrk (commit)                         |                                          |         |
| wrk2 (commit)                        |                                          |         |
| Docker Desktop                       | 4.99.0 (245822), Engine 29.9.3, API 1.56 | runtime |
| WSL                                  |                                          |         |
| WSL kernel                           | 6.18.58.1-microsoft-standard-WSL2        | runtime |

## Defaults to verify

| What                              | Expected                                                                                             | Value                                                                                                                                                                     | Source |
| --------------------------------- | ---------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------ |
| k6 version and image              | Latest stable `grafana/k6`, pinned by digest                                                         |                                                                                                                                                                           |        |
| k6 executors                      | `constant-vus` (closed) and `constant-arrival-rate` (open) exist with these names                    |                                                                                                                                                                           |        |
| k6 summary percentiles            | `summaryTrendStats` defaults to avg, min, med, max, p(90), p(95); p(99) and p(99.9) have to be added |                                                                                                                                                                           |        |
| k6 open model when out of VUs     | Skips iterations and counts them in `dropped_iterations`, with a warning                             |                                                                                                                                                                           |        |
| k6 percentile computation         | From every sample, not a sketch                                                                      |                                                                                                                                                                           |        |
| wrk output                        | `--latency` prints p50, p75, p90, p99 only                                                           |                                                                                                                                                                           |        |
| wrk2 output                       | `--latency` prints a full HdrHistogram percentile spectrum, corrected from intended send times       |                                                                                                                                                                           |        |
| wrk2 calibration                  | The first ~10 s of a run calibrate and are left out of the results                                   |                                                                                                                                                                           |        |
| wrk / wrk2 build                  | Builds from source on Debian with `make` (bundled LuaJIT, needs OpenSSL headers)                     |                                                                                                                                                                           |        |
| `docker pause` on Docker Desktop  | Freezes every process in the container through the cgroup freezer; unpause resumes it                | Freezes cleanly; 20 × 1 s stalls between 977 and 1,024 ms, no failed requests or resets, over the Engine API (the CLI takes ~160 ms per call); see `docs/docker-notes.md` | probe  |
| `--cpuset-cpus` on Docker Desktop | Works, against the VM's 20 virtual CPUs                                                              |                                                                                                                                                                           |        |
| Kestrel defaults                  | Listen backlog 512, no connection limit, HTTP/1.1 keep-alive on                                      |                                                                                                                                                                           |        |
| .NET SDK                          | 11.0.x, pinned in `global.json`                                                                      | 11.0.100, `rollForward` disabled                                                                                                                                          | probe  |
