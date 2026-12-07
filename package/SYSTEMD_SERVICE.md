# Rhino Compute Systemd Service Setup

This document describes how to configure rhino-compute to start automatically on system boot using systemd.

## Installation

When you install rhino-compute via package manager:
```bash
# On AmazonLinux2023
sudo dnf install rhino-compute

# On Ubuntu
sudo apt install rhino-compute
```

The systemd service file is automatically installed, but not enabled by default.

## Configuration

### Setting the API Key

Rhino Compute requires a valid Rhino license token to run. Configure it using an environment file:

1. **Copy the example configuration:**
   ```bash
   sudo cp /etc/rhino-compute/environment.example /etc/rhino-compute/environment
   ```

2. **Edit the configuration file:**
   ```bash
   sudo nano /etc/rhino-compute/environment
   ```

3. **Set your API key:**
   ```bash
   RHINO_TOKEN=your_actual_api_key_here
   ```

4. **Restart the service to apply changes:**
   ```bash
   sudo systemctl restart rhino-compute
   ```

The environment file (`/etc/rhino-compute/environment`) can contain any environment variables needed by the service. It's secured with root-only write access.

## Quick Setup

```bash
# Enable service to start on boot
sudo systemctl enable rhino-compute

# Start the service now
sudo systemctl start rhino-compute
```

## Managing the Service

### Check Service Status
```bash
sudo systemctl status rhino-compute
```

### View Logs
```bash
# Follow logs in real-time
sudo journalctl -u rhino-compute -f

# View recent logs
sudo journalctl -u rhino-compute -n 100
```

### Stop the Service
```bash
sudo systemctl stop rhino-compute
```

### Restart the Service
```bash
sudo systemctl restart rhino-compute
```

### Disable Automatic Startup
```bash
sudo systemctl disable rhino-compute
sudo systemctl stop rhino-compute
```

## Service Configuration

The systemd service file is located at:
- `/usr/lib/systemd/system/rhino-compute.service` (RPM-based systems)
- `/lib/systemd/system/rhino-compute.service` (Debian-based systems)

### Default Configuration

The service runs with these defaults:
- **URL**: `http://0.0.0.0:5000`
- **User**: `rhino-compute` (dedicated system user)
- **Working Directory**: `/usr/lib/rhino-compute`
- **Restart Policy**: Automatic restart on failure

### Customizing the Service

To customize the service (e.g., change port, add API key, adjust child count):

1. Create a systemd override file:
```bash
sudo systemctl edit rhino-compute
```

2. Add your custom configuration:
```ini
[Service]
ExecStart=
ExecStart=/usr/bin/rhino-compute --urls http://0.0.0.0:8080 --childcount 8
```

3. Reload and restart:
```bash
sudo systemctl daemon-reload
sudo systemctl restart rhino-compute
```

### Available Command-Line Options

All rhino-compute command-line options can be used in the systemd service:

- `--urls <url>`: Set listening URL 
- `--port <port>`: Set port number
- `--childcount <n>`: Number of worker processes (default: 4)
- `--spawn-on-startup`: Launch workers immediately
- `--idlespan <seconds>`: Worker idle timeout (default: 3600)
- `--apikey <key>`: Enable API key authentication
- `--timeout <seconds>`: Request timeout (default: 100)
- `--max-request-size <bytes>`: Max request body size (default: 52428800)
- `--load-grasshopper <true|false>`: Load Grasshopper plugin (default: true)

## Usage Metering

With `RHINO_USAGE_METER=1` in `/etc/rhino-compute/environment`, Rhino records the CPU each compute.geometry child
uses, and compute.geometry records each billable request beside it, in `/var/lib/rhino3d/usage` (the `rhino3d`
package creates the folder). Without it nothing is recorded and the service behaves as before.

The service file sets `Delegate=yes`, which lets each child make a cgroup of its own, so the kernel counts its CPU
exactly, with every process it starts (`"cpuSource":"cgroup"` in a usage log's start record). If a customized
service file drops `Delegate=yes`, metering still works but reads `/proc` instead (`"cpuSource":"proc"`), which
misses a process whose parent exits first.

| Variable | Meaning | Default |
|---|---|---|
| `RHINO_USAGE_METER` | `1`, `true`, `yes` or `on` turns metering on | off |
| `RHINO_USAGE_METER_FOLDER` | Another folder for the usage logs; if it can't be written the default is used | `/var/lib/rhino3d/usage` |
| `RHINO_USAGE_METER_CHECKPOINT_SECONDS` | Seconds between Rhino's records, 5 to 300 | 60 |
| `RHINO_USAGE_METER_MIN_FREE_MB` | Free space to keep on the logs' drive; below it the oldest finished logs are deleted | 1024 |
| `RHINO_COMPUTE_TRUST_ACCOUNT_HEADER` | `true` only behind a front door that sets `Rhino-Compute-Account` itself: records it as `accountId` | false |

## MCP Endpoint

With `RHINO_MCP_AUTOSTART_PORT` set in `/etc/rhino-compute/environment`, rhino.compute serves the
RhinoAI MCP server at `POST /mcp` (MCP Streamable HTTP, JSON responses only, no SSE stream; `GET /mcp`
answers 405). Point an MCP client at `http://<host>:5000/mcp` and send `RhinoComputeKey` as a header.
Each compute.geometry child binds its listeners on loopback in a block of 100 ports (first child at
that port, second at +100, ...), so the range `port .. port + 100 * childcount` must be free.

- `initialize` without an `Mcp-Session-Id` header opens a session: a fresh headless document in one of
  the pool's compute.geometry children (started on demand like any other request), with the id returned
  in the `Mcp-Session-Id` response header. Send that header on every later request; each session only
  sees its own document.
- `DELETE /mcp` with the header closes the session and its document. Sessions idle longer than
  `RHINO_COMPUTE_MCP_SESSION_TIMEOUT` seconds (default 3600) are closed as well.
- MCP requests count as activity for `--idlespan`. When the pool has been idle for that long, or on
  `/recycle-children`, the children exit and take their sessions with them; an unknown or expired id
  answers 404 and the client starts a new session with `initialize`.
- Requests without a session header go to a round-robin child's shared startup document.
- Documents are in-memory only: use the `save_doc` tool before closing a session.

## Security Considerations

The service runs as a dedicated `rhino-compute` user with limited privileges:
- No login shell (`/sbin/nologin`)
- Restricted to `/usr/lib/rhino-compute` directory
- Private temporary directory (`PrivateTmp=true`)
- Cannot escalate privileges (`NoNewPrivileges=true`)

## Troubleshooting

### Service fails to start

1. Check the logs:
```bash
sudo journalctl -u rhino-compute -n 50
```

2. Verify rhino3d is installed:
```bash
rpm -q rhino3d  # On RPM-based systems
dpkg -l rhino3d  # On Debian-based systems
```

3. Test manual startup:
```bash
sudo -u rhino-compute /usr/bin/rhino-compute --urls http://0.0.0.0:5000
```

### Port already in use

If port 5000 is already in use, customize the service to use a different port (see "Customizing the Service" above).

### Permission issues

Ensure the rhino-compute user has access to required files:
```bash
sudo ls -la /usr/lib/rhino-compute
```

## Uninstalling

To completely remove rhino-compute:

```bash
# Stop and disable the service
sudo systemctl disable rhino-compute
sudo systemctl stop rhino-compute

# Remove the package
sudo dnf remove rhino-compute  # RPM-based
sudo apt remove rhino-compute  # Debian-based
```

The service user and service file will be cleaned up automatically during package removal.

## Running in Docker / Non-Systemd Environments

If you're running rhino-compute in a Docker container or other environment without systemd:

### Using the Startup Script

The package includes `/usr/bin/rhino-compute-start` which works without systemd:

```bash
# Create environment file
echo "RHINO_TOKEN=your_token_here" > /etc/rhino-compute/environment

# Run directly
/usr/bin/rhino-compute-start
```

### Manual Execution

You can also run directly as the rhino-compute user:

```bash
sudo -u rhino-compute RHINO_TOKEN=your_token \
  /usr/bin/rhino-compute --urls http://0.0.0.0:5000
```
