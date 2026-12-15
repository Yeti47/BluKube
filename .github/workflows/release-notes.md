BluKube is a self-hosted YouTube audio player with a containerized server, a browser client, and a native terminal client. The server streams audio with yt-dlp and ffmpeg, so playback is ad-free.

## Artifacts

- Server image: `ghcr.io/{{OWNER}}/blukube-server:{{TAG}}`
- Web image: `ghcr.io/{{OWNER}}/blukube-web:{{TAG}}`
- TUI archive: `blukube-linux-x64.tar.gz`

## Run the server

```bash
docker run --rm \
  -p 8765:8765 \
  -e BLUKUBE_BIND=0.0.0.0:8765 \
  -e BLUKUBE_TOKEN=replace-me \
  ghcr.io/{{OWNER}}/blukube-server:{{TAG}}
```

## Run the web client

```bash
docker run --rm \
  -p 8080:8080 \
  ghcr.io/{{OWNER}}/blukube-web:{{TAG}}
```

Open `http://127.0.0.1:8080`, confirm or edit the BluKube server URL, and enter the auth token. `BluKube__DefaultServerUrl` is an environment variable you can pass to docker to pre-fill the login form; submitted connection settings are stored in your browser.

## Use the TUI binary

1. Download `blukube-linux-x64.tar.gz` from this release.
2. Extract it with `tar -xzf blukube-linux-x64.tar.gz`.
3. Start the client with `./blukube`.
4. When prompted, enter the BluKube server URL and auth token.
