#!/bin/bash
# Run as root from the staging directory on a dedicated Ubuntu 24.04 Shielded VM.
set -euo pipefail
umask 077
systemd-creds has-tpm2
id telesimple >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin telesimple
install -d -m 755 /opt/telesimple
install -d -m 700 /etc/telesimple /var/lib/telesimple
test ! -e /etc/telesimple/volume.img || { echo 'Volume exists. Refusing to overwrite.'; exit 1; }
tar -xzf companion-linux.tar.gz telesimple-wa
install -m 755 telesimple-wa /opt/telesimple/
install -m 644 scheduler.py /opt/telesimple/
cd /etc/telesimple
head -c 64 /dev/urandom | systemd-creds encrypt --with-key=tpm2 --tpm2-pcrs=7 --name=unlock - unlock.cred
truncate -s 2G volume.img
systemd-creds decrypt --name=unlock unlock.cred - | cryptsetup luksFormat --type luks2 --batch-mode --pbkdf-memory 65536 --key-file=- volume.img
cat > open.sh <<'OPEN'
#!/bin/bash
set -euo pipefail
cd /etc/telesimple
if [[ ! -e /dev/mapper/ts_companion ]]; then
  systemd-creds decrypt --name=unlock unlock.cred - | cryptsetup open --key-file=- volume.img ts_companion
fi
mountpoint -q /var/lib/telesimple || mount -o nodev,nosuid,noexec /dev/mapper/ts_companion /var/lib/telesimple
OPEN
systemd-creds decrypt --name=unlock unlock.cred - | cryptsetup open --key-file=- volume.img ts_companion
mkfs.ext4 -q /dev/mapper/ts_companion
cat > /etc/systemd/system/telesimple-volume.service <<'UNIT'
[Unit]
Description=Mount TeleSimple encrypted companion volume
Before=telesimple.service
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/bash /etc/telesimple/open.sh
ExecStop=/usr/bin/umount /var/lib/telesimple
ExecStop=/usr/sbin/cryptsetup close ts_companion
UNIT
systemctl daemon-reload
systemctl start telesimple-volume
install -m 600 "$OLDPWD/token.sha256" /var/lib/telesimple/
cd /var/lib/telesimple
head -c 32 /dev/urandom > key
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 825 -subj /CN=telesimple-companion -keyout server.pem -out cert.pem
chown telesimple:telesimple . key cert.pem server.pem token.sha256
chmod 700 .
cat > /etc/systemd/system/telesimple.service <<'UNIT'
[Unit]
Description=TeleSimple WhatsApp scheduler
Requires=telesimple-volume.service
After=telesimple-volume.service network-online.target
Wants=network-online.target
[Service]
User=telesimple
Group=telesimple
WorkingDirectory=/var/lib/telesimple
ExecStart=/usr/bin/python3 -B /opt/telesimple/scheduler.py
Restart=always
RestartSec=5
NoNewPrivileges=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectSystem=strict
ProtectHome=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
ReadWritePaths=/var/lib/telesimple
CapabilityBoundingSet=
LimitCORE=0
UMask=0077
[Install]
WantedBy=multi-user.target
UNIT
systemctl daemon-reload
systemctl enable --now telesimple
openssl x509 -in cert.pem -noout -fingerprint -sha256
systemctl is-active telesimple
