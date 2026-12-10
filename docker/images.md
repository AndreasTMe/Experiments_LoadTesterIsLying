# Images

Every image the experiment runs or builds from, pinned by digest. Digests are for `linux/amd64`, read on 2026-12-10
with `docker image inspect --format '{{index .RepoDigests 0}}'`.

## Pulled images

| Image                             | Tag                    | Digest                                                                    | Used for                |
| --------------------------------- | ---------------------- | ------------------------------------------------------------------------- | ----------------------- |
| `mcr.microsoft.com/dotnet/sdk`    | `11.0.100-resolute`    | `sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112` | Service build stage     |
| `mcr.microsoft.com/dotnet/aspnet` | `11.0.1-resolute`      | `sha256:ec42ae2b180bd5ac1bb71d9aa746edacde13428a75ebc4d859917742a63edc30` | Service runtime         |
| `curlimages/curl`                 | `8.24.0`               | `sha256:7e4453d5b75226300a567e6b7b865d8c0da503d1550bbf5cd57849d69c8d9d4c` | Request loops in checks |
| `grafana/k6`                      | `2.4.0`                | `sha256:d41bb79cd8de5a7ad619b53570e3712633e8bff0937010a5c6c57a4747e7a276` | k6 load tool            |

k6 2.4.0 is the latest release (2026-11-12); `k6 version` prints `k6 v2.4.0 (commit/dd9395906d, go1.27.3,
linux/amd64)`. It runs as UID 12345 with entrypoint `k6`. Its help output is in `docker/help/k6/`.

.NET 11 images are on Ubuntu 26.04 (`resolute`); there are no `noble` tags for .NET 11. The SDK tag matches
`global.json`. The runtime is 11.0.1, the newest patch; the SDK 11.0.100 ships with 11.0.0. The runtime image is not
chiseled, so it keeps a shell for reading the cgroup's CPU counters with `docker exec`.

## Built images

| Image                       | Built from                | Image ID                                                                  | Size        |
| --------------------------- | ------------------------- | ------------------------------------------------------------------------- | ----------- |
| `load-tester-lying-service` | `src/Service/Dockerfile`  | `sha256:39f2f467f1c8f966a08e1a72d6d5164b719081c0e7d9e5a088c7ce398ab0bd4a` | 266,287,614 |

```bash
docker build -f src/Service/Dockerfile -t load-tester-lying-service .
```

The image ID changes with every source change. Each run records the ID it used in its `config.json`.

## Service

- Listens on port 8080 (the image's `ASPNETCORE_HTTP_PORTS` default) and runs as UID 1654 (`$APP_UID`).
- `GET /work` hashes a fixed buffer with SHA-256 and returns the hash as hex.
- `POST /admin/dump` writes `server-latencies.csv` (`start_unix_ns,duration_us`) to `/results` and returns
  `{"path", "rows", "dropped"}`. Mount the run's directory at `/results`.
- Settings, as environment variables: `Service__WorkBufferBytes` (default 1,048,576), `Service__LatencyCapacity`
  (default 2,000,000; requests past it are counted in `dropped`, not recorded) and `Service__DumpDirectory` (default
  `/results`).
- ASP.NET Core's own logging is at Warning, so nothing is logged per request.

## Work per request

Measured on 2026-12-10, container pinned with `--cpuset-cpus 4-7`, 1 MiB buffer, after a 3,000-request warm-up. CPU is
the container cgroup's `usage_usec` before and after, divided by the requests, so it includes Kestrel and the runtime,
not just the hash.

| Load                          | Requests | CPU per request | Rate           |
| ----------------------------- | -------- | --------------- | -------------- |
| One at a time (3 runs)        | 5,000    | 791–798 µs      | about 1,170/s  |
| 4 in parallel                 | 10,000   | 603 µs          | 4,343/s        |
| 16 in parallel                | 10,000   | 531 µs          | 6,812/s        |

The handler's own time (the service's log, 1,000 requests one at a time, before warm-up): min 466 µs, p50 481 µs,
p90 514 µs, p99 600 µs, max 6,454 µs (the first request). The hash itself is about 0.47 ms; the rest of the CPU is
Kestrel, the network stack and, one at a time, the thread pool waking up between requests.

At 1,000 requests/s on 4 CPUs the service is about 13–15% busy. After a 1 s stall, the ~1,000 queued requests take
about 1,000 × 0.53 ms ÷ 4 ≈ 133 ms of CPU to clear.
