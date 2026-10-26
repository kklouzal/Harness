#!/bin/sh
# Export a fresh ext4 filesystem (loop image) owned by the workspace user. fsid=0 makes it the
# NFSv4 root (the container root is overlayfs, which cannot be the v4 pseudo root): v4 clients
# mount <server>:/ and v3 clients <server>:/export.
set -e
truncate -s 512M /var/lib/export.img
mkfs.ext4 -q -F /var/lib/export.img
mkdir -p /export
mount -o loop /var/lib/export.img /export
chown 1654:1654 /export
mount -t nfsd nfsd /proc/fs/nfsd
# NFSv4 client tracking: without nfsdcld the kernel logs a recovery-tracking upcall timeout and
# runs a grace period on every start.
mkdir -p /run/rpc_pipefs /var/lib/nfs/nfsdcld
mount -t rpc_pipefs sunrpc /run/rpc_pipefs
nfsdcld
# A fresh server holds new NFSv4 opens for its grace period (90 s by default); keep it short.
echo 10 > /proc/fs/nfsd/nfsv4leasetime
echo 10 > /proc/fs/nfsd/nfsv4gracetime
echo '/export *(rw,sync,no_subtree_check,no_root_squash,insecure,fsid=0)' > /etc/exports
mkdir -p /run/rpcbind
rpcbind -w
exportfs -ra
rpc.nfsd --no-udp 8
rpc.mountd --foreground --no-udp &
mountd=$!
# Stop nfsd while rpcbind is still alive: nfsd unregisters from rpcbind on shutdown, and if the
# container is killed instead, that unregistration blocks the namespace teardown (observed).
# Stop this container with `docker stop`, never only `docker rm -f`.
trap 'rpc.nfsd 0; exportfs -ua; kill "$mountd"; exit 0' TERM INT
echo 'NFS SERVER INITIALIZED'
wait "$mountd"
