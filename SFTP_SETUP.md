# SFTP Setup Guide

How to set up an SFTP server for pgdocker and send backups there. Any server with SSH works: Linux, or Windows with OpenSSH Server.

## Prerequisites

- An SFTP server you can log in to with an SSH key or a password
- A user on that server that can write to the backup folder

## 1. Create an SSH key (if you don't have one)

```bash
ssh-keygen -t ed25519 -f ~/.ssh/backup_ed25519 -N ""
```

Ed25519 and RSA keys in OpenSSH format work, as do PuTTY `.ppk` keys.

## 2. Authorize the key on the server

**Linux server**
```bash
cat backup_ed25519.pub >> ~/.ssh/authorized_keys
chmod 600 ~/.ssh/authorized_keys
```

**Windows server (OpenSSH)**
- Regular user: `C:\Users\<user>\.ssh\authorized_keys`
- User in the Administrators group: `C:\ProgramData\ssh\administrators_authorized_keys` (the per-user file is ignored for administrators)

Then connect once from the machine that runs pgdocker, to check the key and accept the server's fingerprint:
```bash
ssh -i ~/.ssh/backup_ed25519 backup@backup.example.com
```

This step is required: pgdocker only connects to servers whose host key is in `~/.ssh/known_hosts`, as `ssh` does, so nobody on the network can pose as your backup server. Instead of `known_hosts` you can pin the key in the config:

```yaml
sftp:
  hostKeyFingerprint: "SHA256:..."   # check it on the server: ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub
  # knownHostsFile: /path/to/known_hosts   # another file instead of ~/.ssh/known_hosts
```

If the server is unknown, the error shows the fingerprint it presented. Compare it with the one on the server before trusting it.

## 3. Configure pgdocker.yml

### Option A: SSH key (recommended)

```yaml
sftp:
  enabled: true
  host: backup.example.com
  port: 22
  username: backup
  remotePath: /home/backup/postgres
  authentication: key
  privateKey: ~/.ssh/backup_ed25519     # ~ expands to your home folder
```

### Option B: Password

```yaml
sftp:
  enabled: true
  host: backup.example.com
  port: 22
  username: backup
  remotePath: /home/backup/postgres
  authentication: password
```

Don't write the password in the file; set it in an environment variable instead:

```powershell
# Windows (PowerShell)
$env:PGDOCKER_SFTP_PASSWORD = "..."
```
```bash
# Linux / macOS
export PGDOCKER_SFTP_PASSWORD="..."
```

`PGDOCKER_SFTP_HOST`, `PGDOCKER_SFTP_USER` and `PGDOCKER_SFTP_PRIVATE_KEY` override the other settings the same way.

### Encryption (optional)

```yaml
backup:
  compression: true      # required: the archive is what gets encrypted
sftp:
  encrypt: true
```

Set the passphrase in `PGDOCKER_ENCRYPTION_KEY` (never in the file). Each archive is encrypted before upload (AES-256 + HMAC-SHA256, key derived with PBKDF2) and only the `.enc` file goes to the server: the manifest and checksums travel inside it, so not even the database names are readable there. `download` and `restore --remote` decrypt with the same variable and reject a wrong passphrase or a modified file.

**Keep the passphrase safe somewhere else too** (a password manager): if this machine is lost, the remote copies can't be restored without it. A scheduled task reads the variable from your user environment, so set it there (`[Environment]::SetEnvironmentVariable("PGDOCKER_ENCRYPTION_KEY", "...", "User")` on Windows).

### remotePath

The folder is created if it doesn't exist.

| Server | Example |
| --- | --- |
| Linux | `/home/backup/postgres` |
| Windows (OpenSSH) | `/C:/Users/backup/Documents/backups` |
| Relative to the user's home | `backups` |

## Usage

```bash
pgdocker backup -u                                # back up every container and upload
pgdocker backup -u -p                             # ... and apply retention, locally and remotely
pgdocker upload -t moneyflow-db                   # upload the latest backup of one container
pgdocker upload -t moneyflow-db 20261205_213947   # upload a specific backup
pgdocker download -t moneyflow-db 20261205_213947 # download, extract and verify checksums
pgdocker list --remote                            # what is on the server, per container
pgdocker restore -t moneyflow-db --remote         # download the newest and restore it
```

After each file is uploaded, pgdocker checks that the remote size matches the local one. After a download it extracts the archive and checks every SHA-256 checksum; the download fails if one doesn't match.

If the backup succeeds but the upload fails, the local backup is kept, the retention still runs and the exit code is 8.

## Directory Structure

Each container has its own folder, locally and on the server.

### Local
```
backups/
└── moneyflow-db/
    ├── 20261205_213947/
    │   ├── globals.sql
    │   ├── moneyflow.dump
    │   ├── manifest.json
    │   └── sha256.txt
    └── 20261205_213947.zip
```

### On the server
```
<remotePath>/
└── moneyflow-db/
    └── 20261205_213947/
        ├── 20261205_213947.zip     # or the .dump/.sql files when compression is off
        ├── manifest.json
        └── sha256.txt
```

With `encrypt: true` the folder holds only `20261205_213947.zip.enc`.

## Retention

```yaml
retention:
  localDays: 30      # local backups older than this are deleted
  remoteDays: 90     # remote backups older than this are deleted (when sftp is enabled)
```

```bash
pgdocker prune --dry-run   # show what would be deleted, locally and remotely
pgdocker prune             # delete
```

## Security

- **Prefer keys over passwords**, and keep the private key readable only by you (`chmod 600 ~/.ssh/backup_ed25519` on Linux).
- **Protect the config file**: `chmod 600 pgdocker.yml` on Linux. The Linux installer already creates it that way.
- **Use a dedicated user** on the server that can only write to the backup folder:
  ```bash
  # On the server, as root
  useradd -m -s /bin/false backup
  mkdir -p /home/backup/postgres
  chown backup:backup /home/backup/postgres
  chmod 700 /home/backup/postgres
  ```
- **Restrict SSH by IP** in the server's firewall when you can.
- **Server identity is checked**: an unknown or changed host key is refused (see step 2).
- **Encrypt** when the server is not fully yours (see Encryption).

## Troubleshooting

| Problem | Check |
| --- | --- |
| Connection failed | Server is up, port 22 (or `port:`) is open, the host name resolves |
| Host key ... is not trusted | Connect once with `ssh user@host` (or set `hostKeyFingerprint`). If it worked before, the server key changed: find out why before trusting it |
| Cannot decrypt ... wrong PGDOCKER_ENCRYPTION_KEY | The variable is not the passphrase used for that backup, or it is not set in the session running pgdocker |
| Permission denied (publickey) | The key is in the right `authorized_keys` (administrators on Windows use the ProgramData file), and `privateKey` points to it |
| Cannot create remote folder | The SFTP user can write to the parent of `remotePath`; use forward slashes |
| Download fails verification | The remote copy is incomplete or changed; upload it again from a good local backup |

Run any command with `-v` for detailed logs; they are also in `logs/` next to the binary.
