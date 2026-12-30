# Running the platform on AWS

The Mac stays the development machine; the server runs the live desk. Same
layout, same scripts, same domain: `openfno.com` (formerly `console.snehatra.com`) keeps pointing at the
Cloudflare tunnel, which now terminates on the server instead of the Mac. The
FYERS callback URL and every console link stay unchanged.

## What it costs

AWS is not free for this workload. A new account's **Free Plan** carries a credit
(check the exact amount in Billing → Free Tier; it was $100–200 for six months
when this was written) and cannot be charged beyond it — when the credit or the
six months run out, the account has to be upgraded to a paid plan or it stops.
A c7i-flex.large runs about **$62 a month** in Mumbai 24/7 (t4g.medium about $32:
instance ~$25, 40 GB gp3 ~$3, public IPv4 ~$3.6). To make a $200 credit last the six
months, stop the instance outside trading hours (EventBridge Scheduler is free):
22:00–07:00 and weekends off brings c7i-flex.large to ~$25 a month; the console is
offline while it is stopped, trading is not affected. Set a zero-spend budget alert
anyway (Billing → Budgets → Zero spend budget) so nothing surprises you.

## 1. Launch the instance (AWS console)

| Setting | Value |
|---|---|
| Region | **Asia Pacific (Mumbai) ap-south-1** — the exchange and FYERS are here |
| AMI | Ubuntu Server 24.04 LTS (plain, not "Ubuntu Pro"), the architecture of the instance type below |
| Instance type | **c7i-flex.large** (2 vCPU, 4 GB, x86; marked "Free tier eligible" under the Free Plan, ~$62/month against the credit). t4g.medium (Arm, ~$25) is cheaper when the account may launch it. Not Spot: a Spot instance can be taken away mid-session |
| Key pair | create one, download `key.pem`, `chmod 400 key.pem` |
| Network | default VPC, public subnet, **auto-assign public IP: enable** |
| Security group | inbound **SSH (22)** only — from My IP, or from Anywhere when your IP keeps changing (logins are key-only; bootstrap installs fail2ban). **Untick HTTP and HTTPS**: the console is reached through the tunnel, nothing listens on those ports |
| Storage | **40 GB gp3** |

Postgres alone uses 1.3 GB of RAM; the API, the ingestor, the chain poller and
three strategy runners take the rest. 2 GB (t4g.small) is too small.

## 2. Bootstrap the server

```bash
# on the Mac
scp -i key.pem .env ubuntu@<public-ip>:~/.env
ssh -i key.pem ubuntu@<public-ip>

# on the server
curl -fsSL https://raw.githubusercontent.com/helloupendra/algorithmic-trading-engine/main/scripts/aws/bootstrap.sh -o bootstrap.sh
bash bootstrap.sh --tunnel-token '<cloudflare tunnel token>' --env-file ~/.env
```

The tunnel token is the one the Mac uses (Cloudflare → Zero Trust → Networks →
Tunnels → the tunnel → Configure; it is also inside
`~/Library/LaunchAgents/com.algotrading.tunnel.plist` on the Mac). Bootstrap
installs Docker, .NET 10, Node 22, cloudflared, clones the repo, runs
`scripts/setup.sh`, builds, and installs `algotrading-desk.service` (not started
yet). Ten to fifteen minutes; re-run it if a step fails, it continues.

## 3. Move the data

```bash
# on the source: everything except raw ticks, plus the encryption keys
./scripts/aws/migrate-db.sh dump
scp -i key.pem algotrading-*.tar ubuntu@<public-ip>:~/

# on the server
cd ~/algorithmic-trading-engine
./scripts/aws/migrate-db.sh restore ~/algotrading-*.tar
sudo systemctl start algotrading-desk
./scripts/status.sh
```

`restore` starts the API once so the migrations create the schema, loads the
dump, and installs the ASP.NET data-protection keys — the stored FYERS app
credentials, trading PIN and tokens are encrypted with them, so they keep
working without being re-entered.

`restore` empties every table except the raw ticks. On a database that holds any
row it refuses and changes nothing, unless it is given `--wipe algotrading`, the
database's name. A fresh server has no rows, so the first restore needs no flag.
When a load fails it exits non-zero and does not say "done": do not start the
desk on that database. The hypertables (the option bars, the mutual fund NAVs)
travel by their own copy, which has not yet run on a real move, so compare the
per-table counts it prints with the source. `migrate-db.sh`'s header says what
has been checked and how.

## 4. Cut over

Once `./scripts/status.sh` on the server is green and
`https://openfno.com` answers from it, stop the Mac's copies so two
desks never run the same morning:

```bash
# on the Mac
./scripts/install-desk.sh --remove
./scripts/desk.sh --stop
launchctl bootout gui/$(id -u)/com.algotrading.tunnel
```

Cloudflare accepts two connectors on one tunnel, so there is no gap: the server
starts serving before the Mac stops.

## Moving to a new AWS account (from the Drive backups)

If this account is suspended or closed, everything needed to start again is on
Google Drive, outside AWS, refreshed every morning by `archive-to-drive.sh`:

| What | On Drive | Kept |
|---|---|---|
| The database: every table but the raw ticks, with the data-protection keys (`backup-db-to-drive.sh`). Since 2 Dec 2026 the option chain in it starts at the first day the archive below does not hold (`migrate-db.sh dump --leave-archived`), so the dump is about 2.3 GB smaller; the 200-level depth (`dhan_depth200_updates`), the US listings' minute bars (`dhan_global_bars`) and the NIFTY future's trades for the footprint (`dhan_trade_packets`) are left to the archive the same way | `openfno-new:OpenFNO/database/algotrading-<stamp>.tar.enc` | newest 30 |
| Raw ticks, chain snapshots, live bars, the runs' P&L minutes, the 200-level depth and the US minute bars, one folder per day (`archive_to_drive.py`) | `ARCHIVE_REMOTE/YYYY/MM/DD/` | all |
| `.env`, `appsettings.Local.json`, `rclone.conf`, the tunnel token, the systemd units, the crontab, the pager, the broker's `.env` and database — encrypted (`backup-config-to-drive.sh`) | `openfno-new:OpenFNO/config/config-<stamp>.tar.enc` | newest 30 |
| Code | GitHub: `algorithmic-trading-engine`, `openfno-broker` | — |

The database dump is encrypted since 31 Dec 2026 and opens only with the backup key
(`scripts/lib/backup-crypt.sh`): on the server in `~/.config/openfno/db-backup.key`, on
the Mac in `~/OpenFNO-server-backup/db-backup.key` (both mode 600), and in a password
manager. It is not in the config bundle and never on Drive. Put it at the same path on
the new server before the restore. `scripts/check-db-backup.sh` checks Drive every
morning at 08:40; `scripts/aws/restore-check.sh` restores the newest dump into a
throw-away database beside the live one.

The config bundle opens only with `CONFIG_BACKUP_KEY`. Keep that key off the
server: on the Mac in `~/OpenFNO-server-backup/config-backup.key` (mode 600) and
in a password manager.

```bash
# on the Mac: the newest bundle and dump, and open the bundle
rclone lsf openfno-new:OpenFNO/config | sort | tail -1      # → config-<stamp>.tar.enc
rclone copy openfno-new:OpenFNO/config/config-<stamp>.tar.enc .
rclone copy openfno-new:OpenFNO/database/algotrading-<stamp>.tar.enc .   # 8.5 GB
openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 \
  -in config-<stamp>.tar.enc -out config.tar -pass file:"$HOME/OpenFNO-server-backup/config-backup.key"
tar -xf config.tar && cat config/MANIFEST.txt
```

Then, in the new account:

1. Launch the instance as in section 1.
2. Bootstrap as in section 2, with the old tunnel and `.env`:
   `bash bootstrap.sh --tunnel-token "$(cat config/etc/cloudflared/token)" --env-file ~/.env`
   (copy `config/engine/.env` up as `~/.env` first). It is the same Cloudflare
   tunnel, so `openfno.com` follows the new server with no DNS change.
3. Put back what bootstrap does not make: `config/engine/appsettings.Local.json` →
   `src/AlgoTrading.Api/`, `config/home/rclone.conf` → `~/.config/rclone/`,
   `crontab config/crontab.txt`, and the pager —
   `tar -xf config/openfno-pager.tar -C ~`, then `sudo cp` its unit and
   `algotrading-sentinel.service` from `config/etc/systemd/` to
   `/etc/systemd/system/`, `sudo systemctl daemon-reload`, `enable --now` both.
4. Restore the database as in section 3 and start the desk. A daily dump left
   the option chain's archived days on Drive: the restore loads them from
   `ARCHIVE_REMOTE` (so `.env` and `rclone.conf` from step 3 must be in place
   first), one day at a time, each counted against the archive's manifest. If
   Drive cannot be reached it says `RESTORE NOT WHOLE`, exits 4 with everything
   else loaded, and prints the `archive_to_drive.py --restore-before` command to
   run later; the desk can start meanwhile.
5. The broker: `git clone` `openfno-broker`, copy `config/broker/.env` in, start
   it as before (`docker compose`), then load its data:
   `docker exec -i openfno-broker-postgres-1 pg_restore -U <user> -d <db> --clean < config/broker-db.dump`.
6. What belongs to the old machine and must be redone by hand: the brokers'
   static-IP whitelist (SEBI's 2026 rules — register the new Elastic IP with
   FYERS and Angel One, and update `ANGEL_STATIC_IP` in `.env`), the SSH key pair,
   and the security group.

## Day to day

- `sudo systemctl status algotrading-desk`, `tail -f logs/desk.log`, `./scripts/status.sh` — the same log and status as on the Mac. Start and stop the desk with `sudo systemctl start|stop algotrading-desk`; here `scripts/desk.sh --stop` and `--headless` only print that command. Stopping it leaves the API running (`KillMode=process`).
- Deploys: push to GitHub; the desk fetches within two minutes. A console, API or docker-compose change is pulled, built and restarted only when the desk is quiet (weekends, weekdays before 08:40 or after the evening close, no live run); until then the checkout stays at the deployed commit. Scripts and Python alone go out at once. A commit whose API does not build is not deployed: the checkout goes back, Telegram is told, and the next commit is tried (`touch ~/.local/state/algotrading/deploy-now` retries it). An API that must start while the build fails starts from the last good build (`~/.local/state/algotrading/api-last-good`).
- The morning and evening jobs run once a day, recorded in `~/.local/state/algotrading/market-open-<date>` (and `market-close-<date>`); a desk restart does not run them again. A morning job that was cut off is reported on Telegram, not rerun: `scripts/market-open.sh --redeploy-only` deploys the plan without restarting the API or the feeds.
- Switches in `.env`, read when the desk starts (restart it after the close): `DESK_BACKGROUND_OPEN=1` runs the morning job beside the desk's loop; `API_BUILD_CONFIG=Release` builds the API Release and runs its output instead of `dotnet run` (`scripts/desk.sh --restart-api` applies it at once; remove the line and do the same to roll back).
- Migrations run as the API starts, before it answers. The API marks that in `~/.local/state/algotrading/api-migrating`, and the desk leaves it alone for up to 45 minutes (`API_MIGRATION_LIMIT_MIN`), with a Telegram note at the start and the end. Past the limit it restarts the API, which rolls the migration back and starts it again, and says so. Very heavy migrations (a rebuild of a big table that may run longer): apply them by hand first with `dotnet ef database update` while the desk is stopped, then start the desk.
- The FYERS sign-in is still a daily manual step at the console before 09:15; the desk waits for it.
- Logs rotate as on the Mac (`logs/api-until-*.log`); raw ticks age out after seven days by TimescaleDB's retention policy.

## Security posture (checked 2026-09-10, before the URL went public)

- **Nothing but SSH is reachable from the internet.** The security group allows port 22 only;
  the API listens on loopback and is published through the Cloudflare tunnel. Postgres, Redis,
  Grafana and Prometheus are bound to `127.0.0.1` in `docker-compose.yml` as well, so a firewall
  slip cannot expose them. SSH is key-only with fail2ban.
- **Every API route requires a signed-in user** by default (a fallback policy); the only anonymous
  routes are sign-in, token refresh, the broker's OAuth callback, invite acceptance, the
  backend status ping, and the price widgets' feed (`/api/widget/quotes`), which takes a
  per-device key from `WIDGET_KEYS` and answers with index prices only. Admin-only routes carry the Admin policy; module routes check the
  caller's grants. Sign-in is rate-limited in Production.
- **Security headers on every response** (`Program.cs`): a strict Content-Security-Policy
  (only the console's own bundles may run; no third-party script anywhere; the console cannot be
  framed), `X-Content-Type-Options`, `Referrer-Policy`, `Permissions-Policy`, and HSTS for a year
  on HTTPS. The whiteboard's console shows CSP refusals for Excalidraw's optional CDN fonts — that
  is the policy working; the fonts it uses are served locally.
- **Secrets are never in the repository**: `.env` (mode 600) holds them on the host, the broker
  secret, trading PIN and tokens are encrypted at rest with ASP.NET Data Protection (key ring in
  `~/.aspnet/DataProtection-Keys`, mode 700), the pre-commit hook blocks a retired name, and the
  `private/` tree is ignored. JWT signing key is 48 characters; the admin password is 24.
- **Accounts:** demo and test traders are deactivated on the public instance (re-enable from
  Users when needed). Traders never see the platform broker or feed state.
- **At Cloudflare** (dashboard): keep *Always Use HTTPS* on and the minimum TLS at 1.2; the tunnel
  is the only origin.

Grafana's admin password lives only in the host's `.env` (`GRAFANA_ADMIN_PASSWORD`);
reach Grafana through an SSH tunnel (`ssh -L 3000:127.0.0.1:3000 …`), never by opening the port
([monitoring](../../docs/modules/monitoring.md)).
