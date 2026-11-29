# ModsDude

A shared mod repository for moddable games. A group creates a **repo**, uploads mod files to it and
defines **profiles**: named, pinned mod lists. Each member connects their own game and syncs a profile into
it, so everyone runs the same mods at the same versions. Savegames are shared the same way.

The server stores metadata and hands out short-lived links to blob storage. Everything game-specific lives
in client-side game adapters.

> **Beta.** Releases carry users' data forward: the database, blobs and the client's local state. The API
> changes freely, because the API and the client of one build ship together.

- [Repository layout](#repository-layout)
- [Cloud setup](#cloud-setup)
- [Local development](#local-development)
- [Production](#production)
- [CI and releases](#ci-and-releases)

## Repository layout

```
ModsDude.Server/
  ModsDude.Server.Api           ASP.NET Core API, admin pages, Hangfire jobs
  ModsDude.Server.Application   Authorization, and the interfaces storage and persistence implement
  ModsDude.Server.Domain        Entities and invariants (no framework references)
  ModsDude.Server.Persistence   EF Core, PostgreSQL, migrations
  ModsDude.Server.Storage       Azure Blob Storage and SAS links
  ModsDude.Server.ModHub        Farming Simulator ModHub crawler
  *.Tests                       Domain, API, persistence, storage and ModHub parser tests
ModsDude.Client/
  ModsDude.Client.Core          Game adapters, generated API client, sync, content store
  ModsDude.Client.Wpf           The desktop app (Windows only)
  ModsDude.Client.Core.Tests
openapi/v1.json                 The API's OpenAPI document, checked in
scripts/openapi.ps1             Regenerates or verifies openapi/v1.json
scripts/ship.ps1                Ships develop by fast-forwarding main to it
deploy/                         The production server: compose.yml, Caddy, deploy scripts
.github/workflows/ci.yml        Tests on every push; ships from main
```

## Cloud setup

The server is its own sign-in provider: accounts live in its database, and it issues the tokens. Both
development and production need an Azure storage account for files. Use one per environment.

### Storage account

- A standard general-purpose v2 account. The server creates the `mods`, `mod-images` and `savegames`
  containers on startup.
- Whoever the server runs as needs **Storage Blob Data Contributor** on the account. The server signs its
  SAS links with a user delegation key, so no account keys are involved.
- The server must also be able to read the account's soft delete setting, or storage maintenance never
  deletes anything; see [Azure](#azure).
- Never point two databases at one storage account. Storage maintenance binds the account to one
  database and refuses to delete for any other; the admin Storage page can take it over.

### Settings

These committed settings name the storage account and the GitHub repository. Change them when deploying
your own copy.

| File | Setting | Value |
| --- | --- | --- |
| `ModsDude.Server.Api/appsettings.json` | `ClientDownload:GithubRepository` | `https://github.com/<owner>/<repo>` |
| `ModsDude.Server.Api/appsettings.Development.json` | `Storage:StorageAccountName` | The development storage account |
| `ModsDude.Client.Wpf/appsettings.json` | `Updates:GithubRepository` | Same as `ClientDownload:GithubRepository` |
| `ModsDude.Client.Wpf/appsettings.Production.json` | `ModsDudeServer:BaseUrl` | `https://<SITE_ADDRESS>` (see [Production](#production)) |

## Local development

### Prerequisites

- Windows, for the client. The server also builds and runs on Linux and macOS.
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Docker](https://www.docker.com/), for PostgreSQL. A local PostgreSQL 17 works too.
- [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli)
- [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell)
- The NSwag CLI: `dotnet tool install --global NSwag.ConsoleCore`

### One-time setup

1. Trust the ASP.NET Core development certificate. The client talks to the API over HTTPS.
   ```bash
   dotnet dev-certs https --trust
   ```
2. Start PostgreSQL with the credentials `appsettings.Development.json` expects:
   ```bash
   docker run -d --name modsdude-postgres --restart unless-stopped -e POSTGRES_PASSWORD=postgres -p 5432:5432 -v modsdude-postgres:/var/lib/postgresql/data postgres:17.11-trixie
   ```
   The API creates the `modsdude-dev` database and applies migrations when it starts.
3. Sign in to Azure as a user with Storage Blob Data Contributor on the development storage account. The
   API uses this login through `DefaultAzureCredential`.
   ```bash
   az login
   ```
4. Set a password for the admin pages. The username is `admin`. Without a password nobody gets in.
   ```bash
   dotnet user-secrets set "Admin:Password" "<password>" --project ModsDude.Server/ModsDude.Server.Api
   ```
5. Optional: stop the dev API from crawling farming-simulator.com every day.
   ```bash
   dotnet user-secrets set "ModHub:Enabled" "false" --project ModsDude.Server/ModsDude.Server.Api
   ```

### Running

Start the API, then the client:

```bash
dotnet run --project ModsDude.Server/ModsDude.Server.Api
```

```bash
dotnet run --project ModsDude.Client/ModsDude.Client.Wpf
```

The API listens on `https://localhost:7035`, and on `https://localhost:7036` for the admin pages only:

| Address | What |
| --- | --- |
| `https://localhost:7035/swagger` | Swagger UI. Development only; sign in with the Authorize button. |
| `https://localhost:7035/account` | The account pages: sign in, change password and email. |
| `https://localhost:7036/admin` | Admin pages: overview, repos, users, trust codes, storage. |
| `https://localhost:7036/admin/jobs` | Hangfire dashboard. |
| `https://localhost:7035/health` | The running build number. |

A Debug build of the client runs as the **Development** install, separate from an installed copy:

- Settings, sign-in and state: `%LocalAppData%\ModsDude.Development`
- Logs: `%LocalAppData%\ModsDude.Development\logs`. Set `Logging:MinimumLevel` in the client's
  `appsettings.json` for more detail.
- Set `DOTNET_ENVIRONMENT` to run a build as another install.

A local build of the API and the client is build 0. Each refuses to talk to any other build number, so a
local client can't reach the production server.

In development:

- Emails are not sent. Each is written to `%TEMP%\ModsDude\emails` as an HTML file; open it for the link.
- Tokens are signed with OpenIddict's development certificates, which it creates in the Windows user's
  certificate store on first run.

### First use

Signing up takes a trust code or a repo invite. Create a trust code on `/admin`, then choose **Create
account** in the client and enter it. A trust code lets the user create repos; other users sign up with
repo invites.

### Tests

```bash
dotnet test ModsDude.Server/ModsDude.Server.Domain.Tests
dotnet test ModsDude.Server/ModsDude.Server.Api.Tests
dotnet test ModsDude.Server/ModsDude.Server.ModHub.Tests
dotnet test ModsDude.Server/ModsDude.Server.Storage.Tests
dotnet test ModsDude.Server/ModsDude.Server.Persistence.Tests
dotnet test ModsDude.Client/ModsDude.Client.Core.Tests
```

- The persistence tests need PostgreSQL. They **drop and recreate** the database in
  `MODSDUDE_TEST_DATABASE`, which defaults to `modsdude-tests` on the local server above.
- The client tests need Windows: the content store uses hardlinks and the Recycle Bin.

### Changing the API

The client's API code (`ModsDude.Client.Core/ModsDudeServer/Generated.cs`) is generated from the
checked-in OpenAPI document. Never edit it by hand. After a change to the API:

```bash
pwsh scripts/openapi.ps1 -Update
```

The script builds the API to write the document, then regenerates `Generated.cs` with the nswag version
pinned in `.config/dotnet-tools.json`. Nothing needs to be running. To regenerate `Generated.cs` alone:

```bash
dotnet tool restore
cd ModsDude.Client/ModsDude.Client.Core
dotnet nswag run nswag-config.nswag
```

CI fails when `openapi/v1.json` doesn't match the API, or `Generated.cs` doesn't match the document.

### Database migrations

Add a new migration for every model change:

```bash
dotnet ef migrations add <Name> --project ModsDude.Server/ModsDude.Server.Persistence --startup-project ModsDude.Server/ModsDude.Server.Api
```

Install the tool with `dotnet tool install --global dotnet-ef`. The dev API applies migrations on startup;
production applies them during the deploy.

## Production

One Linux server runs three containers from `deploy/compose.yml`:

- **api**: the image CI builds. Its admin pages answer only on port 8081, published on the server's
  loopback and reached over Tailscale; see [Admin pages](#admin-pages).
- **db**: PostgreSQL 17.
- **caddy**: serves `SITE_ADDRESS` over HTTPS with a Let's Encrypt certificate it gets by itself and
  proxies to the API, which serves the landing page too.

Blobs live in the production storage account. Clients install and update from the repository's GitHub
Releases.

Everything on the server lives in `~/modsdude` of the `modsdude` user:

| File | Written by |
| --- | --- |
| `.env` | You, once. The server's settings and secrets; see `deploy/.env.example`. |
| `compose.yml`, `caddy/`, `systemd/`, `deploy.sh`, `prune-images.sh`, `backup.sh` | Every deploy, from `deploy/`. |
| `migrate.sql` | Every deploy, generated by CI. |

Data lives in the Docker volumes `modsdude_db` (the database) and `modsdude_caddy-data` (the
certificates). The database is backed up every hour, every day at 03:00 Swedish time, and by every deploy
before it migrates, to the backup storage account, which keeps hourly backups for 2 days and the others
for 30. Every dump's table of contents is read back before it is uploaded, and every daily one is
restored into a scratch database afterwards. The admin page shows the newest of each.

### Azure

The server signs in to storage as a service principal:

1. In the tenant that owns the storage account, register an application such as `modsdude-vps`.
2. Give it Storage Blob Data Contributor on the production storage account.
3. Give it Storage Blob Data Reader on the backup storage account (see [Backups](#backups)), and nothing
   more there. The server only lists the backups. Anything that can write or delete blobs there, or
   Contributor or Owner, which can read the account keys, would let a stolen server delete the backups.
   Check under Access control (IAM) → Role assignments on the backup account, including roles it inherits
   from its resource group and subscription.
4. On the production storage account, under Access control (IAM), add a custom role such as
   `ModsDude soft delete reader` with only the action `Microsoft.Storage/storageAccounts/blobServices/read`,
   and assign it to `modsdude-vps` there. Storage maintenance reads the soft delete setting with it and
   refuses to delete while it can't. The built-in role with this action, Storage Account Contributor, can
   read the account keys.
5. Create a client secret. Its value, the application (client) ID and the directory (tenant) ID go in
   `.env`.

Client secrets expire. When it has, uploads fail and the API logs that it could not reach the containers
at startup. Create a new secret, put it in `.env` and run `docker compose up --detach api`.

### Backups

A restored database refers to blobs that may have been deleted since, so the production storage account
can be put back to the same moment. On the production storage account, under Data protection:

1. Turn on soft delete for blobs, kept for 31 days.
2. Turn on versioning, the change feed, and point-in-time restore for 30 days.
3. Under Lifecycle management, add a rule that deletes previous versions 31 days after they became
   previous. Without it, every deleted blob is kept forever as a version.

The backups go to a storage account of their own, so the server's credentials, which may delete anything
in the production account, can't touch them:

1. Create a storage account such as `modsdudebackups`, and in it a container named `db-backups`. Its name
   is `BACKUP_STORAGE_ACCOUNT_NAME` in `.env`.
2. Under Lifecycle management, add three rules for block blobs: delete blobs with the prefix
   `db-backups/hourly/` 2 days after they were created, and with `db-backups/daily/` or
   `db-backups/deploy/` after 30 days.
3. On the container, under Access policy, add a stored access policy with only Create, expiring years
   from now. Under Shared access tokens, generate a SAS signed with an account key and that policy. Its
   Blob SAS URL is `BACKUP_SAS_URL` in `.env`. Create can't overwrite or delete, and deleting the policy
   revokes the SAS.
4. Give `modsdude-vps` Storage Blob Data Reader on the backup account, for the admin page, as in
   [Azure](#azure).

At [healthchecks.io](https://healthchecks.io), add two checks that email when a backup is overdue or fails:

| Check | Period | Grace | `.env` |
| --- | --- | --- | --- |
| Hourly | 1 hour | 1 hour | Its ping URL is `BACKUP_PING_HOURLY` |
| Daily | 1 day | 2 hours | Its ping URL is `BACKUP_PING_DAILY` |

A deploy refuses to start while any of these settings is missing from `.env`.

### Sign-in

The server signs and encrypts tokens with two certificates of its own. Generate them on your own machine
and put the four lines it prints in `.env`:

```bash
pwsh scripts/new-token-certificates.ps1
```

They are valid for two years. Replacing them signs every user out.

### Email

Account emails (confirming an address, resetting a password) go through [Resend](https://resend.com):

1. Add the domain in Resend and add the SPF and DKIM records it lists to the domain's DNS. Without them,
   the emails land in spam.
2. Create an API key with sending access. It is `RESEND_API_KEY` in `.env`.

Emails are sent from `ModsDude <no-reply@modsdude.com>`. Set `Email:From` to send from another address.

### Setting up the server

Debian. As root:

1. Update, and let only SSH and the web in:
   ```bash
   apt update && apt upgrade -y
   apt install -y ufw
   ufw allow OpenSSH
   ufw allow 80,443/tcp
   ufw allow 443/udp
   ufw enable
   ```
   Docker opens published ports past ufw, which is why only Caddy publishes any to the internet; the API publishes its admin port on 127.0.0.1 only.
2. Install Docker from Docker's repository. These commands are from
   <https://docs.docker.com/engine/install/debian/>; check there if they fail.
   ```bash
   apt install -y ca-certificates curl
   install -m 0755 -d /etc/apt/keyrings
   curl -fsSL https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc
   chmod a+r /etc/apt/keyrings/docker.asc
   echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian $(. /etc/os-release && echo "$VERSION_CODENAME") stable" > /etc/apt/sources.list.d/docker.list
   apt update
   apt install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
   ```
3. Give the server swap and an early OOM killer. Without swap, a server with under 1 GB of RAM freezes
   instead of recovering when memory runs out. Swap goes to compressed RAM (zram) first, then to a 2 GB
   file. earlyoom kills the API, which Docker restarts, before the server freezes. Transparent huge pages
   only where asked for, since `always` wastes hundreds of MB on a server this small.
   ```bash
   fallocate -l 2G /swapfile
   chmod 600 /swapfile
   mkswap /swapfile
   swapon --priority 10 /swapfile
   echo "/swapfile none swap sw,pri=10 0 0" >> /etc/fstab

   echo madvise > /sys/kernel/mm/transparent_hugepage/enabled
   echo "w /sys/kernel/mm/transparent_hugepage/enabled - - - - madvise" > /etc/tmpfiles.d/thp.conf

   apt install -y zram-tools earlyoom
   printf 'ALGO=zstd\nPERCENT=50\nPRIORITY=100\n' > /etc/default/zramswap
   echo 'EARLYOOM_ARGS="-r 3600 -m 5 -s 10 --prefer ^dotnet$ --avoid ^(postgres|dockerd|containerd|containerd-shim|sshd|tailscaled|systemd.*|caddy)$"' > /etc/default/earlyoom
   systemctl restart zramswap earlyoom
   ```
4. Make a deploy key pair on your own machine. It needs no passphrase, because CI uses it.
   ```bash
   ssh-keygen -t ed25519 -f deploy_key -N ""
   ```
5. Create the user CI deploys as. Membership of the `docker` group is as good as root on this machine.
   ```bash
   adduser --disabled-password --gecos "" modsdude
   usermod -aG docker modsdude
   mkdir -p /home/modsdude/.ssh
   echo '<contents of deploy_key.pub>' > /home/modsdude/.ssh/authorized_keys
   chmod 700 /home/modsdude/.ssh
   chmod 600 /home/modsdude/.ssh/authorized_keys
   chown -R modsdude:modsdude /home/modsdude/.ssh
   loginctl enable-linger modsdude
   ```
   Linger keeps `modsdude`'s systemd units, the backup timers, running while nobody is logged in.
6. As `modsdude` (`su - modsdude`), create `.env` from `deploy/.env.example` and fill it in:
   ```bash
   mkdir ~/modsdude
   nano ~/modsdude/.env
   chmod 600 ~/modsdude/.env
   ```
7. Print the server's host key as a `known_hosts` line, for `DEPLOY_KNOWN_HOSTS` below. Use the server's
   address exactly as it will be in `DEPLOY_HOST`:
   ```bash
   awk -v host=<DEPLOY_HOST> '{print host, $1, $2}' /etc/ssh/ssh_host_ed25519_key.pub
   ```

Then, outside the server:

8. Point `SITE_ADDRESS` at the server in DNS. Open 22, 80 and 443 (TCP, and UDP for 443) in the hosting
   provider's firewall if it has one.
9. Set `ModsDudeServer:BaseUrl` in `ModsDude.Client.Wpf/appsettings.Production.json` to
   `https://<SITE_ADDRESS>` and commit it. CI refuses to release a client that points at localhost.
10. In the GitHub repository's Settings → Secrets and variables → Actions, add these variables:

   | Variable | Value |
   | --- | --- |
   | `SITE_ADDRESS` | The same domain as in `.env` |
   | `DEPLOY_HOST` | The server's address |
   | `DEPLOY_USER` | `modsdude` |
   | `DEPLOY_KNOWN_HOSTS` | The line from step 7 |

   And two secrets: `DEPLOY_SSH_KEY`, the contents of `deploy_key`, the private half (make a new pair if it
   is lost), and `DEPLOY_TOKEN`, the same value as in `.env`.
11. Push to main, or re-run the latest CI run on main. The first deploy creates the database and gets the
    certificate.

The repository must be public: installed clients read releases from it without a token, and the API's
`/download` route redirects browsers to the installer of the release built with it.

### Day to day

As `modsdude`, in `~/modsdude`. After `su - modsdude`, rather than signing in over SSH, `systemctl --user`
and `journalctl --user` first need `export XDG_RUNTIME_DIR=/run/user/$(id -u)`.

| What | Command |
| --- | --- |
| What is running | `docker compose ps` |
| Follow the API's log | `docker compose logs --follow api` |
| Restart the API | `docker compose restart api` |
| A database prompt | `docker compose exec db psql --username modsdude` |
| Back up the database now, as an hourly backup | `systemctl --user start modsdude-backup@hourly` |
| When the backups last ran and run next | `systemctl --user list-timers` |
| The backups' log | `journalctl --user --unit 'modsdude-backup@*'` |

PostgreSQL and Caddy are pinned to exact versions in `deploy/compose.yml`. To update them, change the
tags there and ship. Keep PostgreSQL's Debian release (`-trixie`) unless you also reindex: another one can
sort text differently, which corrupts the indexes.

### Admin pages

The admin page and the Hangfire dashboard are not on the internet. The API serves them only on port 8081,
published on the server's loopback, and Tailscale serves that to your own devices on port 8443:
`https://<machine>.<tailnet>.ts.net:8443/admin` and `/admin/jobs`. Sign in as `admin` with `ADMIN_PASSWORD`.
Caddy holds 443 on every address, so Tailscale must not serve on 443: whichever starts second fails, and
the site goes down if that is Caddy.

To set it up:

1. At [tailscale.com](https://login.tailscale.com), sign up with an account that has two-factor sign-in.
2. In the admin console, on the DNS page, check that MagicDNS is on and enable HTTPS Certificates. The
   certificates are public record, so the tailnet's and the machine's names are too.
3. On the server, as root:
   ```bash
   curl -fsSL https://tailscale.com/install.sh | sh
   tailscale up --accept-dns=false
   ```
   Open the URL it prints and approve the machine. `--accept-dns=false` keeps the server's own DNS: with
   MagicDNS, Tailscale rewrites `/etc/resolv.conf` and the server can fail to resolve anything outside the
   tailnet, which breaks email, sign-in and blob storage.
4. In the admin console, under Machines, give the server a short name such as `modsdude` and disable its
   key expiry. With expiry on, the server leaves the tailnet after 180 days.
5. Let Tailscale's HTTPS through ufw, on the Tailscale interface only:
   ```bash
   ufw allow in on tailscale0 to any port 8443 proto tcp
   ```
6. Once a deploy has started the API with its admin port, serve it, as root:
   ```bash
   tailscale serve --bg --https=8443 http://127.0.0.1:8081
   ```
   It survives reboots. The first visit waits a few seconds for the certificate.
7. Install Tailscale on your phone and computer and sign in with the same account.

Without Tailscale, an SSH tunnel reaches the same port: `ssh -N -L 8081:127.0.0.1:8081 <user>@<server>`,
then `http://localhost:8081/admin`.

### Moving to another server

1. Set up the new server up to and including step 7, and Tailscale as in [Admin pages](#admin-pages).
2. On the old server, stop the API and dump the database:
   ```bash
   cd ~/modsdude
   docker compose stop api
   docker compose exec -T db pg_dump --username modsdude --format custom modsdude > ~/modsdude.dump
   ```
3. Copy `modsdude.dump` to `/home/modsdude/` on the new server.
4. Do steps 7, 9 and 10 for the new server. Its database is then migrated but empty.
5. On the new server, replace it with the dump:
   ```bash
   cd ~/modsdude
   docker compose stop api
   docker compose exec -T db pg_restore --username modsdude --dbname modsdude --clean --if-exists --no-owner < ~/modsdude.dump
   docker compose start api
   ```
6. Once everything works, stop the old server's backups and services. Its volumes stay until
   `docker compose down --volumes`.
   ```bash
   systemctl --user disable --now modsdude-backup-hourly.timer modsdude-backup-daily.timer
   docker compose down
   ```

### Restoring from a backup

1. Stop the API, so nothing changes while the database and the blobs are put back:
   ```bash
   cd ~/modsdude
   docker compose stop api
   ```
2. Download the backup straight to the server:
   1. In the portal, open the backup account's `db-backups` container and the backup's blob under
      `hourly/`, `daily/` or `deploy/`. A deploy's backup is the database just before it migrated. Note its Last modified time on the Overview tab: the dump was complete by
      then.
   2. On its Generate SAS tab, choose only the Read permission and an expiry an hour from now, then
      generate and copy the Blob SAS URL.
   3. Download it on the server. Keep the single quotes, since the URL contains `&`. The leading space
      keeps the URL out of the shell history:
      ```bash
       curl --fail --output ~/modsdude.dump '<Blob SAS URL>'
      ```
   4. Check that `ls -l ~/modsdude.dump` shows the same size as the portal.
3. Put the production storage account's blobs back to that Last modified time. On its Containers page,
   choose Restore containers → Restore all containers, enter the time and start it. The portal shows times in your local time zone, the same as
   Last modified. Or, from a machine signed in to the Azure CLI, using the time in UTC:
   ```bash
   az storage blob restore --resource-group <resource group> --account-name <production account> --time-to-restore <yyyy-MM-ddTHH:mm:ssZ>
   ```
   Not earlier than Last modified: blobs uploaded while the dump ran would be missing. Later is safe:
   blobs the restored database doesn't refer to show as unreferenced on the admin Storage page, to delete
   there by hand. Nothing can be restored to before point-in-time restore was turned on. Wait for the
   restore to finish; the CLI waits by itself.
4. Restore the database and start the API:
   ```bash
   docker compose exec -T db pg_restore --username modsdude --dbname modsdude --clean --if-exists --no-owner < ~/modsdude.dump
   docker compose start api
   ```
5. Open the admin Storage page. If a container's marker is at a later generation than the database, a
   maintenance run or an upload of a deleted mod version's id advanced it after the backup, and storage
   maintenance refuses to delete anything. If the page lists blobs the database refers to as missing,
   undelete them from soft delete in the portal (the container's Show deleted blobs, then Undelete),
   and run maintenance again until none are missing. Then choose Bind storage to this database.

### Upgrading PostgreSQL

A new major version can't read the old one's data:

1. Stop the API and dump the database, as in step 2 of moving.
2. Change the image version in `deploy/compose.yml`, and the volume's path in the container if the image
   moved its data folder (as `postgres:18` did).
3. Remove the `modsdude_db` volume.
4. Deploy, then restore the dump as when moving.

## CI and releases

Work happens on `develop`. `main` is the release branch: it moves forward only to ship what is on
`develop`.

To ship:

```bash
pwsh scripts/ship.ps1
```

It lists the commits and new migrations going out, refuses unless CI passed for `origin/develop`, asks,
and fast-forwards `main` to it. `-WhatIf` only shows what would ship; `-Confirm:$false` skips the question.

`.github/workflows/ci.yml` runs on every push and pull request:

- **Server** (Linux): builds the API, runs the domain, ModHub and persistence tests against a PostgreSQL
  service container, and checks that `openapi/v1.json` matches the API.
- **Client** (Windows): builds the whole solution and runs the client tests.

A push to main also ships. As soon as the run starts, open clients are told an update is on its way, so
their users can save before the API goes down; a run that ends without deploying withdraws that. Then,
each step only after the previous one succeeded:

1. **Build number**: N is the number of commits on main. It refuses to ship a build older than the latest
   release.
2. **Publish the API**: a container image stamped with N, and an idempotent migration script.
3. **Deploy the API**: uploads both to the server, stops the API, backs up and migrates the database in
   one transaction, starts the new API and waits until `/health` reports build N. A failed backup or
   migration leaves the database as it was and starts the old API again.
4. **Release the client**: a self-contained Velopack package published as GitHub release `bN`. Installed
   clients update to it.

The API and the client from the same commit share N, and refuse to talk to any other build.

## Licence

See [LICENSE.txt](LICENSE.txt).
