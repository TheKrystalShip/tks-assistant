# The machine the shell is tried on: ordinary development tools, an account of its own, and nothing of the host's.
FROM archlinux:base-devel
RUN pacman -Syu --noconfirm --needed dotnet-sdk git sqlite lsof psmisc procps-ng iproute2 python python-pytest socat curl which ripgrep && pacman -Scc --noconfirm
RUN useradd -m dev && install -d -o dev -g dev /work
USER dev
WORKDIR /work
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
