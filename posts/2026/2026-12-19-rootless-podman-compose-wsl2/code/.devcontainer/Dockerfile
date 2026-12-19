FROM mcr.microsoft.com/dotnet/sdk:10.0-azurelinux4.0

RUN dnf5 install -y bash ca-certificates curl git \
      podman docker-compose shadow-utils shadow-utils-subid slirp4netns \
    && dnf5 clean all \
    && ln -s /usr/libexec/docker/cli-plugins/docker-compose /usr/local/bin/docker-compose \
    && groupadd --gid 1000 sdk \
    && useradd --uid 1000 --gid sdk --create-home --shell /bin/bash sdk \
    && sed -i '/^sdk:/d' /etc/subuid /etc/subgid \
    && printf '%s\n' 'sdk:10000:55536' >> /etc/subuid \
    && printf '%s\n' 'sdk:10000:55536' >> /etc/subgid \
    && install -d -o sdk -g sdk /home/sdk/.local/share/containers \
      /home/sdk/.vscode-server /home/sdk/.nuget/packages /home/sdk/.npm

COPY containers.conf /etc/containers/containers.conf.d/90-nested.conf
ENV XDG_RUNTIME_DIR=/run/sdk-podman/sdk \
    DOCKER_HOST=unix:///run/sdk-podman/sdk/podman.sock \
    STORAGE_DRIVER=vfs

USER sdk
CMD ["sh", "-c", "umask 077; mkdir -p \"$XDG_RUNTIME_DIR\" && exec podman system service --time=0 \"$DOCKER_HOST\""]
