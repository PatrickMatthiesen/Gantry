FROM debian:bookworm-slim
RUN apt-get update && apt-get install -y --no-install-recommends openssh-server sudo util-linux coreutils \
    && rm -rf /var/lib/apt/lists/* /etc/ssh/ssh_host_* \
    && useradd -m -s /bin/sh gantry \
    && useradd -m -s /bin/sh gantrypw \
    && useradd -m -s /usr/sbin/nologin gantryapp \
    && useradd --badname -m -s /bin/sh 'vaultuser@gantry@target' \
    && printf '%s\n' 'Defaults timestamp_timeout=0, passwd_tries=1' 'gantry ALL=(ALL) NOPASSWD: ALL' 'gantrypw ALL=(ALL) PASSWD: ALL' > /etc/sudoers.d/gantry \
    && chmod 0440 /etc/sudoers.d/gantry \
    && mkdir -p /run/sshd /etc/gantry-test /run/gantry-test
COPY start-sshd /usr/local/bin/start-sshd
COPY systemctl /usr/local/bin/systemctl
COPY mv /usr/local/bin/mv
RUN chmod 0755 /usr/local/bin/start-sshd /usr/local/bin/systemctl /usr/local/bin/mv
ENTRYPOINT ["/usr/local/bin/start-sshd"]
