# Netipam

Netipam is a UniFi-centric, self-hosted IP address management and network visibility tool designed for networks from homelabs to small business.
No cloud required, installs easily in Docker or Linux.

More information on Netipam can be found at https://netipam.com

# Installation

## Linux (Ubuntu/Debian/RockyLinux/AlmaLinux/RHEL/CentOS/Fedora)

> **Note:** this installer downloads the **upstream** release, which does not include the changes or security
> fixes in this repository. To run this code, use Docker (below).

Installer provides options to install, update or uninstall 

`wget https://github.com/nodeplex/Netipam/releases/download/v0.8.7/install-netipam-0.8.7.sh`<br>
`sudo bash install-netipam-0.8.7.sh`<br>


## Docker

Prereqs: Docker + Docker Compose. The compose files build Netipam from this checkout.

#### Get the code and start it:

  `git clone <this repository> netipam && cd netipam`<br>
  `docker compose up -d --build`<br>

For PostgreSQL, create a `.env` file with `POSTGRES_PASSWORD=...` and `NETIPAM_DB_PASSWORD=...`, then use
`docker compose -f docker-compose.postgres.yml up -d --build`.

#### Open the app:

`http://<host-ip>:7088`

## Synology (Container Manager)

Copy this repository to a folder on the NAS (for example `/volume1/docker/netipam`), then in
Container Manager → Projects → Create, select that folder and compose file and deploy.

Open Netipam:<br>
`http://<nas-ip>:7088`<br>

## Security notes

- **HTTPS.** Netipam serves plain HTTP. To encrypt logins, put it behind a reverse proxy that terminates TLS and
  preserves the `Host` header, set `Netipam__TrustedProxies` to the proxy's address or network, and stop publishing
  port 7088 to the rest of the network.
- **Controller certificates.** UniFi and Proxmox certificates are accepted unchecked by default (they are usually
  self-signed). The log prints each certificate's fingerprint; set `Unifi__CertificateSha256` or
  `Proxmox__CertificateSha256` (comma separated) to refuse anything else.
- **Container user.** The container starts as root, gives `/data` to user 1654, then runs the app as that user.
  Backups or scripts on the host that read `/data` may need `sudo`. If `/data` cannot be handed over, the
  container stops; set `NETIPAM_ALLOW_ROOT=1` to run it as root instead.

### Port choice

The default port is **7088** to avoid clashing with common web ports (80/443/8080).  
You can change it in `docker-compose.yml`

Or change the internal port with `ASPNETCORE_URLS` if you want Netipam to listen on a different port inside the container.

More information on Netipam can be found at https://netipam.com
