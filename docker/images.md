# Images

Every image the experiment runs or builds from, pinned by digest. Digests are for `linux/amd64`, read on 2026-12-10
with `docker image inspect --format '{{index .RepoDigests 0}}'`.

## Pulled images

| Image                             | Tag                    | Digest                                                                    | Used for                       |
| --------------------------------- | ---------------------- | ------------------------------------------------------------------------- | ------------------------------ |
| `mcr.microsoft.com/dotnet/sdk`    | `11.0.100-resolute`    | `sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112` | Service build stage            |
| `mcr.microsoft.com/dotnet/aspnet` | `11.0.1-resolute`      | `sha256:ec42ae2b180bd5ac1bb71d9aa746edacde13428a75ebc4d859917742a63edc30` | Service runtime                |
| `curlimages/curl`                 | `8.24.0`               | `sha256:7e4453d5b75226300a567e6b7b865d8c0da503d1550bbf5cd57849d69c8d9d4c` | Request loops in checks        |
| `grafana/k6`                      | `2.4.0`                | `sha256:d41bb79cd8de5a7ad619b53570e3712633e8bff0937010a5c6c57a4747e7a276` | k6 load tool                   |
| `debian`                          | `trixie-20261123-slim` | `sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0` | wrk and wrk2 build and runtime |

k6 2.4.0 is the latest release (2026-11-12); `k6 version` prints `k6 v2.4.0 (commit/dd9395906d, go1.27.3,
linux/amd64)`. It runs as UID 12345 with entrypoint `k6`. Its help output is in `docker/help/k6/`.

.NET 11 images are on Ubuntu 26.04 (`resolute`); there are no `noble` tags for .NET 11. The SDK tag matches
`global.json`. The runtime is 11.0.1, the newest patch; the SDK 11.0.100 ships with 11.0.0. The runtime image is not
chiseled, so it keeps a shell for reading the cgroup's CPU counters with `docker exec`.

## Built images

| Image                            | Built from               | Image ID                                                                  | Size        |
| -------------------------------- | ------------------------ | ------------------------------------------------------------------------- | ----------- |
| `load-tester-lying-service`      | `src/Service/Dockerfile` | `sha256:39f2f467f1c8f966a08e1a72d6d5164b719081c0e7d9e5a088c7ce398ab0bd4a` | 266,287,614 |
| `load-tester-lying-service-lock` | `src/Service/Dockerfile` | `sha256:7486468aac2d950a40a87566630a40ecd78751588c1d9d418ee29ff876ee2828` | 266,304,478 |
| `load-tester-lying-wrk`          | `docker/wrk/Dockerfile`  | `sha256:838c6b0cc8fd986ca6b90fc048458c133d6c01668c0db40705e534c3295556f4` | 88,618,394  |
| `load-tester-lying-wrk2`         | `docker/wrk2/Dockerfile` | `sha256:f3dd760b0dc10068524dfb0133be7c0dcb4dbad0626f66bb525f21d83b716f22` | 88,564,986  |

```bash
docker build -f src/Service/Dockerfile -t load-tester-lying-service .
docker build -f src/Service/Dockerfile -t load-tester-lying-service-lock .
docker build -t load-tester-lying-wrk docker/wrk
docker build -t load-tester-lying-wrk2 docker/wrk2
```

The image ID changes with every source change. Each run records the ID it used in its `config.json`.

`load-tester-lying-service-lock` is the same service with the in-process stall added (`Service__StallMode=lock`); only
the `lock` runs use it. The baseline and `docker pause` runs used the `load-tester-lying-service` image above, built
before that was added, so don't rebuild that tag between runs that are compared with them.

## wrk and wrk2

Both are built from GitHub source tarballs at a pinned commit, downloaded by `ADD --checksum`, so a changed tarball
fails the build. Both run as UID 65534 (`nobody`). The Debian packages come from the archive at build time and aren't
pinned; the runtime OpenSSL at the time of the build is `libssl3t64` 3.5.10-1~deb13u1. TLS isn't used.

| Tool | Commit                                                                                                                | Date       | Tarball SHA-256                                                    | `-v` prints                             |
| ---- | --------------------------------------------------------------------------------------------------------------------- | ---------- | ------------------------------------------------------------------ | --------------------------------------- |
| wrk  | [`a211dd5`](https://github.com/wg/wrk/commit/a211dd5a7050b1f9e8a9870b95513060e72ac4a0), tag `4.2.0`, head of master   | 2021-02-07 | `172dd2788b22b210d37a68f11c91e82fdba6583d2a544f04b398a66507031229` | `wrk 4.2.0 [epoll]`                     |
| wrk2 | [`44a94c1`](https://github.com/giltene/wrk2/commit/44a94c17d8e6a0bac8559b53da76848e430cb7a7), head of master, no tags | 2019-09-24 | `40fb577303ae83bfc211855880696b6e14daf1eaea2a684fe8cf2252c735b47e` | `wrk 4.0.0 [epoll]` (the wrk it forked) |

- **wrk** builds its bundled LuaJIT 2.1 and links Debian's OpenSSL 3 (`WITH_OPENSSL=/usr`) instead of building its
  bundled OpenSSL 1.1.1i. `VER=4.2.0` is passed because the tarball has no git history for `git describe`.
- **wrk2** builds its bundled LuaJIT 2.0.3 and links Debian's OpenSSL 3. It needs the zlib headers to compile
  (`hdr_histogram.c` includes `zlib.h`). Built as is, every run panicked with `PANIC: unprotected error in call to Lua
  API (attempt to index a nil value)`: LuaJIT 2.0.3 writes a corrupt ELF string table when it saves `wrk.lua`'s
  bytecode as an object file, so the symbol is `luaJIT_BC_wr` and `require "wrk"` finds nothing. The Dockerfile builds
  that object from LuaJIT's C output instead, which is correct, and the build fails if `luaJIT_BC_wrk` isn't exported.
  No wrk2 source is changed.
- Compiler warnings (GCC 14.2): wrk2 prints 64-bit counters with `%lld` (harmless on x86-64, where `long` and
  `long long` are both 64-bit) and has unused functions; LuaJIT has misleading-indentation warnings. wrk has none of
  its own.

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
