# Deploying Aethra safely

Read this before you run `deploy/docker-compose.yml` on a machine you care about. It covers what the
stack can do to its host, what you have to configure, which data you must keep, and how to upgrade.

Quick start, on a machine that is only reachable by you:

```bash
cd deploy
cp .env.example .env      # set POSTGRES_PASSWORD and AETHRA_ADMIN_PASSWORD
chmod 600 .env
docker compose up -d --build
```

- [The Docker socket](#the-docker-socket)
- [Required settings](#required-settings)
- [Network exposure, public URLs and TLS](#network-exposure-public-urls-and-tls)
- [Connecting satellites](#connecting-satellites)
- [Persistent data](#persistent-data)
- [Backups](#backups)
- [Upgrades and rollback](#upgrades-and-rollback)
- [Checklist before going public](#checklist-before-going-public)

---

## The Docker socket

The `api` service mounts `/var/run/docker.sock`. **Anything that can write to that socket is root on the
host**: it can start a privileged container that mounts `/` and read or change every file, including the
other containers' data. Mounting it read-only (`:ro`) does not help, because the restriction applies to
the socket file and not to the API behind it.

So with the mount in place, compromising the API process means compromising the host. Treat an Aethra
admin account, and any API key that can deploy, as root on every machine Aethra manages.

### You can run the central without it

The central does not open the socket itself today. Builds, deployments, logs and managed services are
all executed by a **satellite**, the agent that runs on each managed machine; with no satellite
connected, a build fails with `no_satellite` whether or not the socket is mounted. Removing this line
from `docker-compose.yml` therefore takes root-equivalent access away from the internet-facing process:

```yaml
      - /var/run/docker.sock:/var/run/docker.sock
```

### What the satellite can do

The boundary moves, it does not disappear. The installer runs the satellite as a root systemd service that
drives Docker or Podman, and it executes what the central asks. Whoever controls the central can run
containers on every connected machine. The recommended layout is:

- the central on its own small machine, without the socket and without your workloads;
- one satellite on each machine that runs workloads;
- nothing on those machines that you would not hand to an Aethra admin.

---

## Required settings

All of these live in `deploy/.env`, which is git-ignored. [`.env.example`](.env.example) documents each one.

| Variable | Needed | Notes |
|---|---|---|
| `POSTGRES_PASSWORD` | Always | Compose refuses to start without it. PostgreSQL only reads it when the data volume is empty; changing it later also needs an `ALTER ROLE`. |
| `AETHRA_ADMIN_PASSWORD` | Always | Seeds the first admin, only while there are no users. Changing it later does not change the account's password. |
| `AETHRA_ADMIN_EMAIL` | Recommended | Login of that first admin. |
| `AETHRA_PUBLIC_API_URL` | Unless you only use `localhost` | URL the **browser** uses to reach the API. Baked into the web image at build time: after changing it, run `docker compose up -d --build web`. |
| `AETHRA_PUBLIC_WEB_URL` | Unless you only use `localhost` | Origin of the web UI. Becomes the CORS allowlist: exact origin, no path, no trailing slash, no `*`. |
| `AETHRA_TLS_EMAIL` | To issue certificates | Contact address for Let's Encrypt. |
| `AETHRA_TLS_STAGING` | To issue certificates | Leave it `true` until issuance works; then `false` for trusted certificates. |
| `AETHRA_ALLOW_BOOTSTRAP_LOGIN` | No | Keep `false`. |
| `ASPNETCORE_ENVIRONMENT` | No | Keep `Production` on anything reachable from another machine. |

Two more settings are **not** wired to `.env`. Put them in a `deploy/docker-compose.override.yml`, which
Compose merges automatically:

```yaml
services:
  api:
    environment:
      # Only answer Aethra's own routes (/auth, /api, /hubs, /mcp...) on this hostname. Without it they
      # answer on every hostname that reaches the API, including those of the apps it proxies.
      Panel__Hosts__0: aethra.example.com
      # URL satellites use to reach the central.
      Aethra__CentralPublicUrl: https://aethra.example.com
```

With `Panel__Hosts__0` set and the API in a container, scripts that call it as `localhost` also need
`Panel__LocalPeers__0`. The main [README](../README.md#with-docker) explains it.

---

## Network exposure, public URLs and TLS

What the stack publishes by default:

| Port | Service | Bound to |
|---|---|---|
| 5080 | API, proxy, SignalR hubs, MCP | **all interfaces**, plain HTTP |
| 3000 | Web UI | **all interfaces**, plain HTTP |
| 5001 | Image registry, **no authentication** | `127.0.0.1` |
| — | PostgreSQL | not published |

**Nothing in this stack terminates TLS.** The API container only listens on plain HTTP, so signing in over
the network without something in front of it sends the password in clear text. For anything beyond your own
machine:

1. **Bind the ports to loopback.** Docker's published ports bypass `ufw` and `firewalld` rules, so do not
   rely on the host firewall for this. In `.env`:

   ```dotenv
   AETHRA_API_PORT=127.0.0.1:5080
   AETHRA_WEB_PORT=127.0.0.1:3000
   ```

2. **Put a reverse proxy or a tunnel in front** (Caddy, nginx, Traefik, Cloudflare Tunnel) that terminates
   HTTPS. The simplest layout is one hostname: `/api`, `/auth`, `/hubs`, `/openapi`, `/mcp` and `/webhooks`
   go to port 5080, everything else to port 3000. It must allow WebSockets on `/hubs`.
   [Deployment topologies](../docs/deployment-topologies.md) (in Spanish) covers this layout and the one
   with separate origins, including CORS.

3. **Make the proxy set `X-Forwarded-Proto` and `X-Forwarded-For` itself**, replacing whatever the client
   sent. The session cookie is only marked `Secure` when Aethra knows the request was HTTPS. Aethra accepts
   these headers from any peer, which is another reason why port 5080 must not be reachable directly.

4. **Set both public URLs** to the HTTPS address and rebuild the web image:

   ```dotenv
   AETHRA_PUBLIC_API_URL=https://aethra.example.com
   AETHRA_PUBLIC_WEB_URL=https://aethra.example.com
   ```

To issue certificates through Let's Encrypt, Aethra answers the HTTP-01 challenge itself, so
`http://<domain>/.well-known/acme-challenge/` on port 80 has to reach the API.

Keep the registry on loopback. If another machine needs it, put authentication and TLS in front first:
whoever can push to it decides which code you run.

---

## Connecting satellites

- Satellites open the connection to the central, so a managed machine needs no inbound port for Aethra.
  Installing one from the UI does need SSH access to it.
- `Aethra__CentralPublicUrl` must be an address the managed machine can reach. `localhost` there means the
  managed machine itself.
- Use an `https://` URL. The satellite token travels over that connection and the installer downloads the
  binary from it; over plain HTTP, anyone on the path can take over the machine.
- Check the SSH host key the UI shows against the machine's own before you accept it.

---

## Persistent data

| Data | Where | If you lose it |
|---|---|---|
| Database | volume `aethra-postgres-data` | Everything: projects, routes, users, settings, encrypted secrets. |
| Data Protection keys | volume `aethra-keys` (`/keys`) | Every encrypted value in the database becomes unreadable for good: application secrets, integration credentials, webhook secrets, certificate keys, TOTP secrets **and user passwords**, so nobody can sign in. |
| Built images | volume `aethra-registry-data` | Can be rebuilt. |

`docker compose down` keeps the volumes. **`docker compose down -v` deletes them.**

### Two paths that are not on a volume

The default Compose file does not persist these, so they disappear when the `api` container is recreated,
which includes every upgrade:

- `/var/lib/aethra/backups`: managed-service backups whose destination is `volume://...`;
- `/data/notes`: images attached to notes.

If you use either feature, add this to `docker-compose.override.yml` **before** storing anything there:

```yaml
services:
  api:
    volumes:
      - aethra-backups:/var/lib/aethra/backups
      - aethra-notes:/data/notes

volumes:
  aethra-backups:
    name: aethra-backups
  aethra-notes:
    name: aethra-notes
```

If the container already holds files, copy them out first with `docker cp aethra-api:<path> <destination>`.

---

## Backups

The backups you configure inside Aethra are for your managed services. Aethra's own state is yours to back
up, and it has two halves that are useless apart: **the database and the Data Protection keys**. From
`deploy/`:

```bash
umask 077
docker compose exec -T postgres pg_dump -U aethra -Fc aethra > aethra.dump
docker run --rm -v aethra-keys:/keys:ro alpine tar -cz -C /keys . > aethra-keys.tgz
```

- The keys are stored unencrypted. The two files together reveal every secret Aethra holds, so encrypt them
  and keep them off this machine, ideally in different places.
- New keys are added over time (every 90 days by default), so back up both regularly and not just once.
- Keep a copy of `.env` and `docker-compose.override.yml` too.

To restore on a clean machine, with the same Aethra version that made the dump:

```bash
docker compose up -d postgres
docker compose exec -T postgres pg_restore -U aethra -d aethra --clean --if-exists < aethra.dump
docker run --rm -i -v aethra-keys:/keys alpine tar -xz -C /keys < aethra-keys.tgz
docker compose up -d --build
```

Compose warns that `aethra-keys` was not created by it; that is expected. Rehearse the restore once, on
another machine. Signing in and opening an application's secrets proves that both halves match.

---

## Upgrades and rollback

The API applies pending database migrations when it starts (`Aethra__ApplyMigrationsOnStart: "true"`).

1. Read the [changelog](../CHANGELOG.md), in particular anything under **Breaking**.
2. Take a [backup](#backups).
3. Update the code and rebuild: `git pull && docker compose up -d --build`.
4. Check that it is ready: `curl -fsS http://localhost:5080/health/ready`, and `docker compose logs api`.

- **Run a single API container.** If you run several, or apply migrations from a pipeline, set
  `Aethra__ApplyMigrationsOnStart` to `"false"` and migrate as a separate step.
- **There is no automatic way back.** An older version is not guaranteed to work against a migrated
  database. To roll back, check out the previous version and restore the backup from step 2.
- **Do not change the major version of the `postgres` image in place.** PostgreSQL will not start on
  another major version's data directory. Dump, start with an empty volume, and restore.

---

## Checklist before going public

- [ ] Both passwords are long and unique, and `.env` is readable only by you.
- [ ] Ports 5080 and 3000 are bound to `127.0.0.1`, checked from another machine.
- [ ] HTTPS works, and both public URLs use it.
- [ ] `Panel__Hosts__0` is set.
- [ ] The Docker socket mount is removed, or you accept that the API is root on this host.
- [ ] Two-factor authentication is on for every admin.
- [ ] Database and Data Protection keys are backed up off the machine, and you have restored them once.

Found a hole in any of this? See [SECURITY.md](../SECURITY.md).
