# Disposable kernel NFS server (nfsd: v3, v4.1, v4.2) for scripts/test-storage-helper. It runs
# in this container's network namespace; the host must have the nfsd module loaded. A stall is
# simulated by dropping NFS traffic inside this namespace (a silent server).
# (NFS-Ganesha 5 from Ubuntu 24.04 was tried first and answered EREMOTEIO to Linux 7.0 clients
# for directory LOOKUPP/READDIR on v4.x, so it cannot stand in for a real server.)
FROM ubuntu:24.04
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends nfs-kernel-server e2fsprogs iptables \
    && rm -rf /var/lib/apt/lists/*
COPY --chmod=0755 start.sh /start.sh
CMD ["/start.sh"]
