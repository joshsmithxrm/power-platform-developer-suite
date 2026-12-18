# PPDS Development Container
# Base: .NET 10.0 devcontainer image (Ubuntu 24.04 Noble)
# Includes: .NET 8/9/10 SDKs, Node.js 26, PowerShell 7, GitHub CLI
FROM mcr.microsoft.com/devcontainers/dotnet:10.0

# Install additional .NET SDKs for multi-target testing (net8.0, net9.0)
COPY --from=mcr.microsoft.com/dotnet/sdk:8.0 /usr/share/dotnet/sdk /usr/share/dotnet/sdk
COPY --from=mcr.microsoft.com/dotnet/sdk:8.0 /usr/share/dotnet/shared /usr/share/dotnet/shared
COPY --from=mcr.microsoft.com/dotnet/sdk:9.0 /usr/share/dotnet/sdk /usr/share/dotnet/sdk
COPY --from=mcr.microsoft.com/dotnet/sdk:9.0 /usr/share/dotnet/shared /usr/share/dotnet/shared

# Install the exact SDK that global.json pins. The base image's 10.0 SDK is in a
# different feature band, and global.json's latestPatch roll-forward stays inside
# its band, so without this restore and build fail. Keep in step with global.json
# (tests/test_devcontainer_sdk_pin.py checks it).
ARG DOTNET_SDK_VERSION=10.0.115
RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
    && bash /tmp/dotnet-install.sh --version "${DOTNET_SDK_VERSION}" --install-dir /usr/share/dotnet \
    && rm /tmp/dotnet-install.sh

# Match the repository tooling major in .nvmrc.
ARG NODE_MAJOR=26
RUN curl -fsSL "https://deb.nodesource.com/setup_${NODE_MAJOR}.x" | bash - \
    && apt-get install -y --no-install-recommends nodejs \
    && npm install -g npm@latest

# Install PowerShell 7 (requires Microsoft package repo for Ubuntu)
RUN apt-get update \
    && apt-get install -y --no-install-recommends wget apt-transport-https \
    && wget -q "https://packages.microsoft.com/config/ubuntu/24.04/packages-microsoft-prod.deb" \
    && dpkg -i packages-microsoft-prod.deb \
    && rm packages-microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y --no-install-recommends powershell

# Install GitHub CLI
RUN (type -p wget >/dev/null || apt-get install -y --no-install-recommends wget) \
    && mkdir -p -m 755 /etc/apt/keyrings \
    && wget -qO- https://cli.github.com/packages/githubcli-archive-keyring.gpg \
       | tee /etc/apt/keyrings/githubcli-archive-keyring.gpg > /dev/null \
    && echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/githubcli-archive-keyring.gpg] \
       https://cli.github.com/packages stable main" \
       | tee /etc/apt/sources.list.d/github-cli.list > /dev/null \
    && apt-get update \
    && apt-get install -y --no-install-recommends gh

# Configure UTF-8 locale (required for Terminal.Gui box-drawing characters)
RUN apt-get update && apt-get install -y --no-install-recommends locales \
    && sed -i '/en_US.UTF-8/s/^# //g' /etc/locale.gen \
    && locale-gen

# Libraries and a virtual display for the VS Code extension's end-to-end tests
# (npm run ext:test:e2e under xvfb-run), and pytest for the Python policy tests.
# python-is-python3 provides the python command for hooks and local test runs
# (tests/test_devcontainer_python_command.py checks it).
# shellcheck and file are for work on the shell scripts under scripts/ and the
# workflow run steps; neither is in the base image.
RUN apt-get update && apt-get install -y --no-install-recommends \
       xvfb xauth libglib2.0-0t64 libgtk-3-0t64 libnss3 libasound2t64 libxss1 libgbm1 \
       libxkbfile1 libsecret-1-0 libdrm2 libxshmfence1 libatk-bridge2.0-0t64 \
       python3-pytest python3-yaml python-is-python3 shellcheck file

# Clean up apt cache
RUN apt-get clean && rm -rf /var/lib/apt/lists/*

# The workspace volume can contain a different revision of the repository.
# Run the setup script shipped with this image, even on an existing volume.
COPY setup.sh /usr/local/share/ppds/setup.sh
RUN sed -i 's/\r$//' /usr/local/share/ppds/setup.sh && bash -n /usr/local/share/ppds/setup.sh
# Named volume ownership is independent of the host account.
RUN test "$(id -u vscode):$(id -g vscode)" = 1000:1000
USER vscode

# Set terminal and locale for TUI support (Terminal.Gui)
ENV TERM=xterm-256color
ENV LANG=en_US.UTF-8
ENV LC_ALL=en_US.UTF-8
