---
name: verify
description: Build, launch and drive the real Console, Host and Web UI to verify a change at runtime.
---

# Verify SkiJobControl at runtime

Build: `dotnet build SkiJobControl.slnx -c Release` (.NET 11 SDK). `B=bin/Release/net11.0`, `P=<repo>`.
Use a temporary `jobs.json`: the Console permanently deletes finished jobs older than `Console:JobRetentionDays` at startup.

Console: run from `SkiJobControl.Console/`, otherwise `wwwroot` is not found and there is no Web UI.
```bash
cd $P/SkiJobControl.Console && Security__ApiKey=$K Console__HttpPort=15249 Console__GrpcPort=15250 \
  Repository__JobsFilePath=$TMP/jobs.json dotnet $B/SkiJobControl.Console.dll
```
Host:
```bash
Host__NodeId=n1 Host__ConsoleUrl=http://127.0.0.1:15250 Host__ApiKey=$K Host__MetricsPort=19464 Host__WorkerPath=dotnet \
  Host__WorkerArguments=$P/SkiJobControl.Worker/$B/SkiJobControl.Worker.dll Repository__JobsFilePath=$TMP/jobs.json \
  dotnet $P/SkiJobControl.Host/$B/SkiJobControl.Host.dll
```

Worth driving: the Web UI (enter the key, 套用, 產生模擬 Job, Pause / Scale), `/api/jobs/stats`, `/health`, `/metrics` on both,
`kill -9` of a busy Worker, SIGTERM of a Host with a long job (`{"durationMs":60000}`), an unreadable `jobs.json`.

Gotchas
- `/api` allows 300 requests a minute per IP, then answers 429.
- A Host whose metrics were scraped waits up to 20 s for another scrape before it exits.
- Queue metrics are sampled every 15 s.
- Alert expressions: run `prom/prometheus` with `--network host` and look at `/api/v1/rules`.
