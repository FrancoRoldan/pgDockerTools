# pgDocker Tools — PostgreSQL Docker Backup Management CLI

A cross-platform CLI (Windows and Linux) that backs up, restores and copies PostgreSQL databases running in Docker containers, and keeps copies on an SFTP server and/or an S3 bucket.

## Current Status: v0.3 (Active Development)

### Features

- **Backup**
  - Every PostgreSQL container of this machine and of other hosts (through Docker over SSH) from one config file, or one with `-t`
  - PostgreSQL user read from each container's `POSTGRES_USER`
  - Global objects (`pg_dumpall --globals-only`) and one `pg_dump -Fc` per database
  - Manifest and SHA-256 checksums; compression (.zip on Windows, .tar.gz on Linux)
  - Docker volumes next to the databases (e.g. the app's uploaded files), as `.tar.gz`
  - Optional upload to SFTP and/or S3 (`-u`) and retention (`-p`) after the backup
- **Restore**
  - Latest or a named backup, all databases or one (`-d`), local or straight from SFTP or S3 (`--remote`)
  - Into the backup's own container, other containers (`--to`, repeatable) or containers on other hosts (`--to host:container`)
  - Under another database name (`--as`)
  - Drop and recreate an existing database (`--clean`), with confirmation and a safety dump of what is dropped
- **Drill**: restores a backup into a temporary PostgreSQL container and checks it, to prove backups really restore
- **Schedule**: one command registers a daily run in Task Scheduler (Windows) or cron (Linux)
- **Alerts**: failures of backup, prune and drill go to a webhook (Slack, Discord, ...) and/or Telegram
- **Verify**: SHA-256 check of every file in a backup
- **List / Info**: backups per container, and the details of one
- **Prune**: retention by age, locally and on the remote destinations, with `--dry-run`
- **S3**: any bucket or S3-compatible storage, credentials from the AWS default chain (environment, `~/.aws` profile, EC2 instance role), multipart uploads, size check after upload, optional encryption
- **SFTP**: key or password authentication, server identity checked against `known_hosts` or a pinned fingerprint, optional encryption before upload, size check after upload, checksum check after download
- **Large databases**: dumps stream straight to disk and restores stream from it, so memory use doesn't grow with database size
- **Safe to automate**: a lock keeps two runs from overlapping; logs go to the console and to one file per day

## Quick Start

### Prerequisites

- Docker, with the PostgreSQL containers running
- [.NET 10 SDK](https://dotnet.microsoft.com/download), only to build

### Installation

No admin rights needed. From the repo root:

**Windows**
```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

**Linux**
```bash
sh scripts/install.sh
```

This builds a single self-contained binary, installs it to `%LOCALAPPDATA%\Programs\pgdocker` (Windows) or `~/.local/share/pgdocker` (Linux), adds it to your user PATH and creates `pgdocker.yml` next to it from `pgdocker.template.yml`. Edit that file, open a new terminal and run:

```bash
pgdocker backup
pgdocker list
```

To update, `git pull` and run the same command again: the binary is replaced and your `pgdocker.yml` is kept.

## Configuration

The CLI looks for `pgdocker.yml` in this order:
1. Current working directory
2. Directory of the executable (where the installer puts it)
3. A custom path with `-c`: `pgdocker backup -c /path/to/config.yml`

`pgdocker.template.yml` documents every option; copy it to `pgdocker.yml` (git-ignored) and edit it.

```yaml
postgres:
  - container: moneyflow-db      # user read from the container's POSTGRES_USER
  - container: stockflow-db
  - container: turnosflow-db
    username: turnosflow         # only needed when it differs
  - container: moneyflow-db      # same name, on another machine:
    host: test-server            # a name under hosts:, below
  - container: notesflow-db
    volumes:                     # Docker volumes backed up with it (docker volume ls)
      - notesflow_files_data

backup:
  path: ./backups                # relative to where you run pgdocker
  compression: true
  verify: true
  excludeDatabases:
    - template0
    - template1

retention:
  localDays: 30
  remoteDays: 90                 # used on sftp and s3

sftp:
  enabled: true
  host: backup.example.com
  port: 22
  username: backup
  remotePath: /home/backup/postgres
  authentication: key            # or: password
  privateKey: ~/.ssh/id_ed25519
  encrypt: false                 # true: upload only an encrypted archive (key in PGDOCKER_ENCRYPTION_KEY)
  # hostKeyFingerprint: "SHA256:..."   # optional; otherwise the server must be in ~/.ssh/known_hosts

s3:                              # optional; can be on together with sftp
  enabled: true
  bucket: my-backups
  prefix: pgdocker               # s3://my-backups/pgdocker/<container>/<backup-name>/
  region: us-east-2
  # profile: backups             # a profile in ~/.aws; empty = default chain
  # endpoint: https://...        # S3-compatible storage (MinIO, R2, an emulator)
  # forcePathStyle: true
  # storageClass: STANDARD_IA
  encrypt: false

alerts:                          # optional, where failures are reported
  webhook: https://hooks.slack.com/services/...   # or PGDOCKER_ALERT_WEBHOOK
  telegram:
    botToken: ""                 # or PGDOCKER_TELEGRAM_TOKEN
    chatId: "123456789"

hosts:                           # other machines' Docker: for host: above and restore --to host:container
  test-server: ssh://deploy@test-server
```

- **Containers**: use the exact name from `docker ps --format "{{.Names}}"`. Ports don't matter: pgdocker runs `pg_dump` inside each container with `docker exec`. With Compose and no `container_name`, the name is `<folder>-<service>-1`. The old single-container form (`container:` directly under `postgres:`) still works.
- **Containers on other machines**: add `host:` with a name from `hosts:`. Every command then reaches that container through the other machine's Docker (see [Other hosts](#other-hosts)); the dump still lands on this machine. Such a container is named `<host>:<container>`, e.g. `-t test-server:moneyflow-db`; the bare name works when no other host has it.
- **Which container a command uses**: `backup`, `prune` and `list` run on every container unless you pass `-t <container>`. `restore`, `verify`, `info`, `upload` and `download` need `-t` when more than one is configured. If one container fails, the others still run and the exit code reports the failure.
- **Folders**: backups are kept per container, `<backup.path>/<container>/` locally, `<remotePath>/<container>/` on the SFTP server and `<prefix>/<container>/` in S3; for a container on another host, `<host>/<container>/`.
- **Remote destinations**: `-u`, `upload` and `prune` use every enabled one (sftp, s3); if one fails the others still run. `list --remote`, `download` and `restore --remote` read from one: the only one enabled, or S3 when both are; `--store sftp|s3` picks it.
- **Volumes**: each one is read and written by a throwaway `alpine:3` container (`backup.volumeImage`) through the container's Docker engine, so volumes on other hosts work too. Owners and permissions are kept. Files written while the backup runs may be caught half-way: for a consistent copy, stop the app first.
- **Environment variables** for secrets, so they stay out of the file: `PGDOCKER_SFTP_PASSWORD`, `PGDOCKER_ENCRYPTION_KEY`, `PGDOCKER_ALERT_WEBHOOK`, `PGDOCKER_TELEGRAM_TOKEN`. `PGDOCKER_SFTP_HOST`, `PGDOCKER_SFTP_USER`, `PGDOCKER_SFTP_PRIVATE_KEY` and `PGDOCKER_S3_BUCKET` override those settings too. S3 credentials are the standard AWS ones (`AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY`, `AWS_PROFILE`, or the instance role).

See [SFTP_SETUP.md](SFTP_SETUP.md) for the SFTP server side.

## Commands

```
backup     Create a backup of PostgreSQL databases
restore    Restore databases from a backup
verify     Verify the integrity of a backup
list       List available backups (--remote: on SFTP or S3)
info       Show information about a backup
upload     Upload a backup to every enabled remote destination (SFTP, S3)
download   Download a backup from SFTP or S3, extract and verify it
prune      Remove old backups according to the retention policy
drill      Prove a backup restores, in a temporary container
schedule   Run pgdocker automatically every day (set, show, remove)
```

`pgdocker --help`, `pgdocker <command> --help` and `pgdocker --version` describe every option.

Options for every command:

| Option | Meaning |
| --- | --- |
| `-c, --config <file>` | Configuration file (default `pgdocker.yml`) |
| `-t, --target <container>` | Container to work on |
| `-v, --verbose` | Debug logs on the console |
| `-q, --quiet` | Only warnings and errors on the console |

`backup`, `prune`, `restore` and `drill` take a lock, so a scheduled run and a manual one never overlap: the second one stops with a message.

### Backup

```bash
pgdocker backup                          # every container
pgdocker backup -t moneyflow-db          # one container
pgdocker backup -t moneyflow-db -d moneyflow
pgdocker backup -u -p                    # then upload and apply retention
```

| Option | Meaning |
| --- | --- |
| `-d, --database <name>` | Only this database (needs `-t` when several containers are configured) |
| `-u, --upload` | Upload to the remote destinations (SFTP, S3) afterwards |
| `-p, --prune` | Apply the retention policy afterwards |

If the backup succeeds but the upload or the retention fails, the backup is kept and reported as created; the exit code is 8 (upload) or 9 (retention).

### Restore

`-t` picks the backup's container. Without `--to`, the backup goes back into that same container.

```bash
pgdocker restore -t moneyflow-db                             # latest backup, all databases
pgdocker restore -t moneyflow-db 20261205_213947 -d moneyflow --clean

# Copy into two test containers, replacing what is there
pgdocker restore -t moneyflow-db -d moneyflow --to moneyflow-test-db --to moneyflow-qa-db --clean

# Into a container on another host (see "Restore on other hosts")
pgdocker restore -t moneyflow-db -d moneyflow --to test-server:moneyflow-db --clean

# Next to the original, under another name
pgdocker restore -t moneyflow-db -d moneyflow --as moneyflow_copy

# Straight from the remote copy (downloads, verifies, restores; --store sftp|s3 when both are on)
pgdocker restore -t moneyflow-db --remote
```

| Option | Meaning |
| --- | --- |
| `[backup-name]` | Backup to restore (default: latest) |
| `-d, --database <name>` | Only this database; it must be in the backup |
| `--to <container>` or `--to <host>:<container>` | Where to restore; repeat for several |
| `--as <name>` | Database name in the destination (one database; letters, digits, `_`, `-`) |
| `--clean` | Drop and recreate the database if it already exists |
| `--no-safety-backup` | Don't dump an existing database before `--clean` drops it |
| `--remote` | Download the backup from the remote destination first (`latest` = newest there) |
| `--store <sftp\|s3>` | Remote destination to read from |
| `--no-volumes` | Don't restore the backup's Docker volumes |
| `-y, --yes` | Skip the confirmation |

Before `--clean` drops a database it is dumped to `<backup.path>/_safety/<destination>/<database>_<time>.dump`, so a wrong `--to` can be undone; if that dump fails, nothing is dropped. These files are not deleted by `prune`.

**Volumes** (`volumes:` under the container): a full restore (no `-d`, no `--as`) also restores them, into volumes with the same name on the destination's Docker; a missing volume is created. A volume that already has files is only replaced with `--clean`, and is saved first to `<backup.path>/_safety/<destination>/<volume>_<time>.volume.tar.gz`. `--no-volumes` leaves them out; `drill` never restores them. A volume created by pgdocker before `docker compose up` makes Compose warn that it "already exists" and use it as is.

The backup is verified once and restored into each destination in turn; if one fails, the others still run, and each destination is reported with ✓ or ✗. In a container other than the backup's own, roles (`globals.sql`) are not restored and objects are owned by that container's user (`pg_restore --no-owner --no-acl`), so the source's users never reach other environments.

<a id="other-hosts"></a>
#### Other hosts

Containers on other machines are reached through their Docker engine, named under `hosts:`. The value is any `DOCKER_HOST`, usually `ssh://user@server`. Nothing needs to be installed on the server besides Docker.

- **Backup**: declare the container with `host:` under `postgres:`. `pg_dump` runs on that machine and its output streams to this one, so the backup, its upload and its retention work like a local container's. Without `--to`, `restore` puts it back into that same container.
- **Restore**: a destination `--to <host>:<container>` restores into a container on that machine, whether or not it is under `postgres:`.

Requirements for `ssh://`:
- The SSH key must log in without a password (`ssh user@server` works without prompting) and the server must be in your `known_hosts`. Connect once with `ssh user@server` to accept it.
- `docker` must be on the PATH of that user's SSH session, and the user must be allowed to run it (on Linux, the `docker` group).
- Test it with: `docker -H ssh://user@server ps`

Access to a Docker engine is equivalent to administrator access on that server: use a dedicated user and key.

### Verify, list and info

```bash
pgdocker verify -t moneyflow-db                  # latest backup
pgdocker verify -t moneyflow-db 20261205_213947
pgdocker list                                    # every container
pgdocker list --remote                           # what is on the remote destination (--store sftp|s3)
pgdocker info -t moneyflow-db 20261205_213947
```

### Drill

```bash
pgdocker drill                                   # latest backup of every container
pgdocker drill -t moneyflow-db 20261205_213947
```

Starts a temporary `postgres:<major>-alpine` container (the major version recorded in the backup), restores the backup into it, counts the tables of every database and removes the container, also when something fails. A checksum only proves the file didn't change; a drill proves it restores. Failures are alerted like a failed backup.

### Schedule

```bash
pgdocker schedule set --at 03:00                          # every day: backup -u -p
pgdocker schedule set --at 03:00 --run "backup -u -p"     # the same, explicit
pgdocker schedule show                                    # command, next and last run
pgdocker schedule remove
```

- **Windows**: a Task Scheduler task named `pgdocker` that runs as you, only while you are signed in (Docker Desktop and your SSH key need your session). A run missed while the PC was off starts as soon as it can.
- **Linux**: a line in your `crontab`, marked `# pgdocker`; your other jobs are kept. cron does not catch up on missed runs.
- One schedule at a time: `set` replaces it. A `-c` you pass is stored with its full path.

### Alerts

When `backup`, `prune` or `drill` fails, the failure is sent to every channel under `alerts:`:
- **webhook**: a POST with JSON `{"text": ..., "content": ...}`, which Slack and Discord incoming webhooks accept as is.
- **Telegram**: create a bot with @BotFather, put its token in `PGDOCKER_TELEGRAM_TOKEN` and your chat id in `chatId`.

An alert that cannot be sent is logged and never hides the original failure.

### Upload and download

```bash
pgdocker upload -t moneyflow-db                  # latest backup
pgdocker upload -t moneyflow-db 20261205_213947
pgdocker download -t moneyflow-db 20261205_213947
```

`download` extracts the archive and checks the SHA-256 checksums.

**Encryption** (`sftp.encrypt: true`): the archive is encrypted before upload with the passphrase in `PGDOCKER_ENCRYPTION_KEY` (AES-256 with HMAC-SHA256, key derived with PBKDF2), and only the `.enc` file goes to the server: manifest and checksums travel inside it. `download` decrypts it with the same variable; a wrong passphrase or a modified file is rejected. Keep the passphrase somewhere safe besides this machine: without it the remote copies cannot be restored. Needs `backup.compression: true`.

**Server identity**: pgdocker only connects to an SFTP server whose host key is in `~/.ssh/known_hosts` (connect once with `ssh user@server`) or matches `sftp.hostKeyFingerprint`. An unknown server is refused and the error shows its fingerprint.

### Prune

```bash
pgdocker prune --dry-run                         # show what would be deleted
pgdocker prune                                   # delete, locally and on SFTP and S3
```

## Backup Structure

```
backups/
└── moneyflow-db/
    ├── 20261205_213947/
    │   ├── globals.sql          # roles and permissions
    │   ├── moneyflow.dump       # one pg_dump -Fc per database
    │   ├── <volume>.volume.tar.gz   # one per volume in volumes:
    │   ├── manifest.json        # metadata
    │   └── sha256.txt           # checksums
    └── 20261205_213947.zip      # when compression is on (.tar.gz on Linux)
```

On the SFTP server (`<remotePath>/<container>/<backup-name>/`) and in S3 (`<prefix>/<container>/<backup-name>/`), each backup holds the archive (or the dump files when compression is off), `manifest.json` and `sha256.txt`.

### manifest.json

```json
{
  "ToolVersion": "1.0.0",
  "CreatedAt": "2026-12-05T21:39:47Z",
  "Container": "moneyflow-db",
  "PostgresVersion": "16.15",
  "Databases": [
    { "Name": "moneyflow", "File": "moneyflow.dump" }
  ],
  "Volumes": [
    { "Name": "notesflow_files_data", "File": "notesflow_files_data.volume.tar.gz" }
  ]
}
```

## Logging

Logs go to the console and to `logs/pgdocker-YYYYMMDD.log` next to the binary (one file per day, last 30 kept). `-q` only quiets the console; the file always gets the full log.

```
2026-12-05 18:39:47.123 -03:00 [INF] Starting backup
2026-12-05 18:39:47.456 -03:00 [INF] Container moneyflow-db is running
2026-12-05 18:39:48.789 -03:00 [INF] Backup completed successfully in 2470ms
```

## Exit Codes

```
0  Success
1  General error
2  Configuration error
3  Docker unavailable
4  PostgreSQL unavailable
5  Backup failed
6  Restore failed
7  Integrity verification failed
8  Remote upload or download failed (SFTP, S3)
9  Retention failed
```

## Development

### Project Structure

```
pgDockerTools/
├── src/
│   ├── PgDocker.Core/           # Models, interfaces, exit codes
│   ├── PgDocker.Services/       # Service implementations
│   └── PgDocker.Cli/            # CLI entry point
├── tests/
│   └── PgDocker.UnitTests/      # Unit and integration tests
├── Directory.Build.props        # Version of every project
├── scripts/                     # install.ps1 / install.sh: one-command install
├── pgdocker.template.yml        # Configuration template (copy to pgdocker.yml)
└── SFTP_SETUP.md                # SFTP server setup
```

### Build and run from source

```bash
dotnet build
dotnet run --project src/PgDocker.Cli -- backup -c pgdocker.yml
```

### Running Tests

```bash
dotnet test                                   # all, including integration tests (need Docker)
dotnet test --filter Category!=Integration    # only fast unit tests
```

Integration tests start real PostgreSQL, SFTP and S3 (Adobe S3Mock) containers and cover backup, verify, restore (other containers, other names, named hosts, safety dumps, volumes), drill, large streams, and the SFTP and S3 round trips with host key checking and encryption.

The version lives in `Directory.Build.props`; it is written to every manifest and shown by `pgdocker --version`.

## Next Steps

1. Reach hosts without SSH: AWS EC2 through SSM Session Manager and Azure VMs through Bastion
2. Prune the `_safety` dumps by age
3. More engines (SQL Server, MySQL)

## License

MIT
