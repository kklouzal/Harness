# Disposable Samba server for scripts/test-storage-helper (SMB3 only, one user whose
# password arrives at run time in SMB_PASSWORD).
FROM ubuntu:24.04
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends samba \
    && rm -rf /var/lib/apt/lists/*
RUN useradd -M -u 2000 harnesssmb && mkdir -p /share && chown 2000:2000 /share
COPY smb.conf /etc/samba/smb.conf
CMD ["/bin/sh", "-c", "printf '%s\\n%s\\n' \"$SMB_PASSWORD\" \"$SMB_PASSWORD\" | smbpasswd -a -s harnesssmb >/dev/null && exec smbd --foreground --no-process-group --debug-stdout"]
