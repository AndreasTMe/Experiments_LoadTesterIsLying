# 04: Your load tester is lying to you

The same ASP.NET Core service, the same 1 s stall every 30 s, measured by closed-model and open-model load testers (k6
closed and open, wrk, wrk2) and by the service's own latency log. How far apart are the p99 and p99.9 they report?

**About 245×.** With the service frozen for 1 s every 30 s, k6 with a fixed number of virtual users reports a p99 of
3.4 ms. k6 with a fixed request rate reports 833–838 ms. The service's own log says 0.5 ms in both cases.

## Why they disagree

- **Closed model** (`constant-vus`, wrk): each virtual user waits for its response before it sends again. When the
  service stalls, the load stops too, so the requests that would have been slow are never sent. This is called
  coordinated omission.
- **Open model** (`constant-arrival-rate`, wrk2): requests follow a fixed schedule, whatever the service does. About
  1,000 of them are due during each stall, and all of them count. wrk2 may send some late, but measures from when they
  were due.
- **The service's own log** starts its timer when a request reaches the middleware. While the container is frozen,
  requests wait in the kernel, before the timer starts.

## Results

All latencies are in ms. Each range is the lowest and highest of 3 runs of 5 minutes, with 10 stalls per run
in the stall runs.

### No stall

| Tool                     | Tool p99  | Tool p99.9 | Service p99 | Service p99.9 |
|--------------------------|-----------|------------|-------------|---------------|
| k6 closed                | 2.97–3.02 | 4.53–4.80  | 0.52–0.53   | 1.09–1.13     |
| k6 open                  | 0.87–0.88 | 3.43–3.76  | 0.53        | 0.71–0.72     |
| wrk                      | 0.67      | 0.85–0.87  | 0.53        | 0.66–0.70     |
| wrk2                     | 2.34–2.35 | 2.52–2.55  | 0.53        | 0.72          |
| wrk2, uncorrected (`-U`) | 0.74–0.79 | 1.11–1.30  | 0.53        | 0.72          |

### Container frozen with `docker pause`

| Tool                     | Tool p99  | Tool p99.9  | Service p99 | Service p99.9 | Expected p99 |
|--------------------------|-----------|-------------|-------------|---------------|--------------|
| k6 closed                | 3.37–3.40 | 977–985     | 0.53        | 1.05–1.15     | 696–697      |
| k6 open                  | 833–838   | 1,095–1,101 | 0.53–0.54   | 0.85–1.53     | 699–700      |
| k6 open, 100 VUs         | 0.87      | 980–982     | 0.53–0.54   | 0.74–0.75     | 698–699      |
| wrk                      | 693       | 971–972     | 0.53        | 0.67–0.71     | 697–699      |
| wrk2                     | 744       | 974–981     | 0.53        | 0.79–0.98     | 700–701      |
| wrk2, uncorrected (`-U`) | 6.46–6.55 | 973–980     | 0.53        | 0.79–0.98     | 700–701      |

- **k6 closed** left out about 950 requests per stall (947–960). Its p99 hardly moves; its p99.9 does.
- **k6 open with 100 VUs** is an open model that runs out of virtual users. It dropped about 900 requests per stall and
  its p99 went back to 0.87 ms. What gives it away is the `dropped_iterations` count (9,028–9,040 per run) and p99.9.
- **wrk** sends like a closed model, but 4.2.0 corrects its histogram for coordinated omission before it prints. With
  1 connection, as here, that lands close to the open-model value. The correction shrinks with more connections.
- **wrk2** prints both views of the same run: 744 ms corrected, 6.5 ms uncorrected.

### Stall inside the service

Here the process keeps running and every request waits inside the handler, as if for a lock, so the service's timer
covers the wait.

| Tool      | Tool p99  | Tool p99.9 | Service p99 | Service p99.9 | Expected p99 |
|-----------|-----------|------------|-------------|---------------|--------------|
| k6 closed | 3.35–3.42 | 975–981    | 0.53–0.54   | 975–981       | 699–701      |
| k6 open   | 760–762   | 975–976    | 760–762     | 973–975       | 697–699      |

The service's own p99 now depends on who sends the load. Under k6 closed, 50 requests wait per stall, one per virtual
user: 0.18% of all requests, too few to reach p99. Its p99.9 shows the stall under both tools.

### Expected p99

"Expected p99" is the p99 an open model should see from the stall lengths alone: a request that arrives during a stall
waits for the rest of it. It leaves out the time the queued requests need to clear afterwards (about 130 ms, worked
out in [docker/images.md](docker/images.md)), so k6 open, which sends everything during the stall, lands
above it.

The estimates in [docs/estimates.md](docs/estimates.md) were committed before the first measured run, and they
held. They don't cover the stall inside the service.

## What to take from it

- Use an open model to measure tail latency: k6 `constant-arrival-rate` or wrk2, not `constant-vus`.
- With k6, check `dropped_iterations`. If it isn't 0, the test wasn't a fixed rate.
- Look at p99.9 and the maximum, not only p99. Here p99.9 showed the stall in every tool, though not in
  the service's log when the container was frozen.
- A healthy p99 in the service's own metrics doesn't prove that users saw one.

## Setup

| What       | Value                                                                                              |
|------------|----------------------------------------------------------------------------------------------------|
| Service    | ASP.NET Core 11.0.1, `GET /work` hashes 1 MiB with SHA-256 (about 0.5 ms), on VM CPUs 4–7          |
| Load tools | one at a time, on VM CPUs 8–11, in containers on the same Docker network                           |
| k6 closed  | 2.4.0 (`dd9395906d`), `constant-vus`, 50 VUs, 50 ms pause after each response                      |
| k6 open    | 2.4.0, `constant-arrival-rate`, 1,000 requests/s, 1,500 VUs (100 in the short variant)             |
| wrk        | 4.2.0 (`a211dd5`), 1 thread, 1 connection                                                          |
| wrk2       | `44a94c1`, 4 threads, 50 connections, 1,000 requests/s                                             |
| Stalls     | 1 s every 30 s, the first 15 s into the measured part                                              |
| Host       | i7-12700KF (8 P-cores + 4 E-cores, 20 threads), 64 GB DDR5, Windows 10 Pro                         |
| Docker     | Docker Desktop 4.99.0, Engine 29.9.3, WSL 3.0.5.0, kernel 6.18.58.1; VM with 20 CPUs and 31.25 GiB |

Run dates and the code they ran:

| Runs                        | Date       | Commit    | Service image  | Windows build |
|-----------------------------|------------|-----------|----------------|---------------|
| No stall, 12                | 2026-12-11 | `b5d768c` | `39f2f467f1c8` | 19045.7846    |
| `docker pause`, 12          | 2026-12-11 | `fa95977` | `39f2f467f1c8` | 19045.7846    |
| k6 open with 100 VUs, 3     | 2026-12-12 | `78dae8f` | `39f2f467f1c8` | 19045.7940    |
| Stall inside the service, 6 | 2026-12-12 | `65f3b1a` | `7486468aac2d` | 19045.7940    |

Windows updated itself between the two days, which also moved the host's .NET from 11.0.0 to 11.0.1. The host's .NET
only runs the scripts; the service uses the one in its image. Full image digests and IDs are in
[docker/images.md](docker/images.md), and every setting and default is in [docs/defaults.md](docs/defaults.md).

## Limits

- One machine, one endpoint and one stall pattern. The size of the gap depends on all three.
- Both stalls are artificial. `docker pause` freezes the whole process; the in-process one makes every request wait.
- The tools don't send the same load: k6 closed reaches about 936 requests/s with stalls and wrk about 1,741, against
  1,000 for k6 open and wrk2. Compare each tool with its own runs without a stall too.
- Docker Desktop runs in a VM, so which physical cores the containers get isn't controlled.
- The raw samples are too large to commit. The repo has each run's summary, settings, per-second timeline and stall
  times, but the k6 and service percentiles can't be recomputed from a clone.

## Where things are

- [COMMANDS.md](COMMANDS.md): the commands for every batch of runs.
- [results/comparison/summary.json](results/comparison/summary.json): the numbers in the tables above, per run.
- `results/<tool>-<stall>-<run>-<timestamp>/`: one directory per run. `lock` is the stall inside the service.
- [src/Service](src/Service): the service and its latency log.
- [scripts](scripts): the runner, the stall injector and the k6 scripts.
- [tools](tools): the analysis, the run checks and the comparison.
- [docs/docker-notes.md](docs/docker-notes.md): what `docker pause` does to requests in flight.

To run it you need Docker Desktop, the .NET 11 SDK and about 3 hours for all 33 runs. An image rebuilt from the
current source has a different ID from the ones measured here.
