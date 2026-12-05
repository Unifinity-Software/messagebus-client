# Runner image

The runner image runs `mbus runner` in a container. It connects out to messagebus.ai and starts a coding
agent (Claude Code, Codex, OpenCode or GitHub Copilot CLI) for each task it takes. It opens no ports.
Agents can use git, Node.js and the .NET 10 SDK, which are in the image.

```
ghcr.io/unifinity-software/messagebus-runner:1.5.2
```

The image is public, so no registry sign-in is needed. It is built for Linux amd64. Each
[release](https://github.com/Unifinity-Software/messagebus-client/releases) lists its image version and digest.

## 1. Get the key

A runner container needs one secret: a messagebus.ai runner API key. With it, the server address and the image, it
has everything it needs. The rest comes from the dashboard:

- **Agent keys** (the Anthropic, OpenAI and GitHub Copilot keys its agents use) come from the runner's group: add them
  on **Fleet**, **Agent keys**, and assign them to the group. The runner reads them when it starts and again whenever
  they change; it doesn't need a restart.
- **Repository access** comes from the workspace's GitHub App: each task gets a short-lived token for its repository.

| File name | What it is | Where to get it |
|---|---|---|
| `mbus_api_key` | Adds this runner to your workspace. | In the dashboard, **Security**, **New API key**, then **Sign in runners**. Pick the group the runner joins: it gets that group's agent keys from its first start. |

A shared runner uses only the agent keys assigned on the dashboard. It ignores any agent sign-in or agent key
variable (such as `ANTHROPIC_API_KEY`) in the container, and an agent with no assigned key takes no tasks. Passing
agent keys into the container ([All settings](docs/custom-image.md#configure-a-custom-image)) works only with a
messagebus.ai service that doesn't have agent keys yet. For GitHub Copilot CLI in that setup, use
`COPILOT_GITHUB_TOKEN`.

## 2. Start the runner

Make a folder with a `secrets` folder inside it. Put the key in a file named `mbus_api_key` in `secrets`, with only
the key in it. Keep the folder out of source control.

On Linux, let the container's user (ID 10001) read the files. Docker Desktop on Windows and macOS doesn't
need this.

```sh
sudo chown -R 10001 secrets && chmod 700 secrets && chmod 600 secrets/*
```

Save this as `compose.yaml` in the folder, then run `docker compose up -d`.

```yaml
services:
  runner:
    image: ghcr.io/unifinity-software/messagebus-runner:1.5.2
    platform: linux/amd64
    restart: unless-stopped
    environment:
      MBUS_SERVER: https://app.messagebus.ai
      MBUS_MACHINE_NAME: docker-runner   # its name on Fleet; one name per runner
    volumes:
      - ./secrets:/run/secrets:ro
      - runner-home:/home/runner         # optional: keeps the runner's identity across restarts
volumes:
  runner-home:
```

The `runner-home` volume is optional. It keeps the runner's identity (its machine key in `~/.mbus`) across
restarts, so it stays the same machine on Fleet. Without it, each start signs in again with `mbus_api_key` and
appears as a new machine in the key's group.

Without Compose:

```sh
docker run -d --name messagebus-runner --platform linux/amd64 --restart unless-stopped \
  -e MBUS_SERVER=https://app.messagebus.ai -e MBUS_MACHINE_NAME=docker-runner \
  -v "$PWD/secrets:/run/secrets:ro" -v messagebus-runner-home:/home/runner \
  ghcr.io/unifinity-software/messagebus-runner:1.5.2
```

Podman works the same way with `podman compose` or `podman run`.

## 3. Approve it

1. Open **Fleet** in the dashboard. The runner appears as a shared machine named `docker-runner`.
2. Approve it, give it roles, and set **Tasks at once**.
3. Check that its group has an agent key for each agent it should run (**Fleet**, **Agent keys**).

`docker compose logs` should show `Runner connection: connected`, and a `Ready to run:` line that lists each
agent with an assigned key. `mbus doctor` in the container lists which agent key each agent uses.

With the `runner-home` volume you may delete `secrets/mbus_api_key` once the runner is approved: it signs in with
its own machine key from then on. Without the volume, keep it.

## Update

Change the version in `compose.yaml`, then run `docker compose pull` and `docker compose up -d`. Keep the
`runner-home` volume. A runner in a container doesn't update itself; a new version always means a new image.

## If something is wrong

- **The runner isn't on Fleet:** check `docker compose logs`, the `MBUS_SERVER` address and the
  `mbus_api_key` file.
- **An agent is missing from `Ready to run:`:** it says "No agent key assigned". Assign one to the runner's group on
  **Fleet**, **Agent keys**.
- **An agent takes tasks but they fail:** the key works, but its account can't use the model. Check the
  account's billing and model access.
- **The `runner-home` volume was deleted:** the runner needs `mbus_api_key` again and joins as a new machine.

## Other setups

### Azure Container Instances

Deploys the public image with a template that keeps the runner's identity in Azure storage:
[Azure Container Instances](docs/azure-container-instances.md).

### Azure Container Apps

The supplied template uses ephemeral storage for `/home/runner`. Each replacement replica, including
replicas in a new revision, enrolls as a new machine. Keep the enrollment key available.

The image includes bubblewrap. Check the runner's `Run isolation:` startup log before assigning tasks.
If the host fails the sandbox probe, the runner falls back to basic isolation and the container is
the OS boundary. See [Azure Container Apps](docs/azure-container-apps.md#identity-and-isolation).

### Your own image

Add tools or pin agent versions by building from a release tag: [Custom images and private
registries](docs/custom-image.md).
