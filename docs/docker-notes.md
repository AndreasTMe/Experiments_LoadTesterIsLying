# Docker notes

What `docker pause` does to the service on this machine, observed on 2026-12-10 with Docker Desktop 4.99.0, Engine
29.9.3 (API 1.56), cgroup v2 with the `cgroupfs` driver, WSL2 kernel 6.18.58.1-microsoft-standard-WSL2.

## How the stall is made

`scripts/stall.cs` calls the Engine API's `POST /containers/{name}/pause` and `/unpause` over Docker Desktop's named
pipe (`\\.\pipe\dockerDesktopLinuxEngine`). Docker pauses a container with the cgroup freezer: every process in it
stops, and nothing in it runs until unpause.

It doesn't run the `docker` CLI, because each CLI call took 156–180 ms (5 pauses and 5 unpauses), and the freeze
happens at an unknown point inside that. Over the API, with the pipe connection kept open, each call takes 12–25 ms.

The unpause is requested `--length-ms` after the pause was requested, so the frozen time equals the length when both
calls take about as long. Each stall's row in `stalls.csv` gives two bounds:

- **At least** `unpause_requested − pause_done`: the container was frozen for all of this.
- **At most** `unpause_done − pause_requested`: it was running before and after.

## The check: 20 pauses of 1 s

Setup: the service pinned to CPUs 4–7 on a user-defined bridge network; two `curl` loops in containers on the same
network, each pinned to its own 2 CPUs, sending one request at a time for the whole run:

- **keep-alive:** one connection, reused for every request.
- **new connection:** `Connection: close`, so every request opens a new TCP connection.

The injector ran 20 stalls of 1 s, the first after 3 s and then every 5 s.

| What                                   | Result                                                           |
| -------------------------------------- | ---------------------------------------------------------------- |
| Frozen time, lower bound               | 976.7–988.6 ms                                                   |
| Frozen time, upper bound               | 1,014.1–1,024.3 ms                                               |
| Requests, keep-alive loop              | 120,185, none failed, 1 connection                               |
| Requests, new-connection loop          | 103,997, none failed, 103,997 connections                        |
| Requests over 100 ms, per loop         | 20, one per stall, slowest 1,001–1,005 ms                        |
| Slow requests outside a stall          | 0                                                                |
| Connection resets or curl errors       | 0                                                                |

Every pause is within 1 s ± 50 ms on both bounds. Each slow request finished 8–15 ms before the injector's
`unpause_done`: the container thaws partway through the unpause call, and the call returns a little later.

### Requests wait, they don't fail

A request sent while the container is frozen waits, and is answered when it thaws, on both loops. That includes the
new connections: the kernel completes the TCP handshake and queues the connection in the listen socket's accept queue
without the process, so a frozen Kestrel still accepts connections, it just doesn't read them until it thaws. With one
connection per stall this is far below Kestrel's listen backlog; a load tool that opens hundreds of new connections
during a stall could fill the queue, and is worth checking when the open-model k6 runs.

### What the service's own log saw

The service logged all 224,203 requests (no drops). Its p50 is 465 µs and p99.9 833 µs, yet both loops had a 1 s
request in every stall. The log has only 17 requests over 100 ms, the slowest 1,004.5 ms, not 40:

- No request started inside a frozen window, and the service's request start times have a gap of 1,006–1,010 ms around
  each stall.
- A request that was already inside the timing middleware when the freeze hit is logged with the whole stall in its
  duration. Each loop spends about half its time inside the handler, so about half the stalls caught each loop's
  request there: 17 of 40.
- A request that arrived during the freeze waited in the kernel and was timed only from when Kestrel read it after the
  thaw, so the log shows it as an ordinary 0.5 ms request.

So the service's log sees a stall only through the requests that happen to be in the handler at that moment. At 1,000
requests/s and 0.5 ms each that is about 0.5 requests per stall, while about 1,000 arrive during it.

### Clocks

The injector timestamps with the Windows clock, and curl and the service with the Docker VM's clock. They agree to
within the unpause call: no service request starts inside a window the injector knows was frozen, and the slow curl
requests end 8–15 ms before `unpause_done`, inside the 14–24 ms the unpause call took.
