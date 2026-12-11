"""Install the CAM3 relay on the Pi as the current non-root user."""
import argparse
import ipaddress
import os
from pathlib import Path
import pwd
import shutil
import subprocess


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--upstream-host', required=True,
                        help='R4 notebook IPv4 on the Pi AP network')
    args = parser.parse_args()
    address = str(ipaddress.IPv4Address(args.upstream_host))
    if os.getuid() == 0:
        parser.error('Run as the normal Pi user; sudo is used only for systemd installation.')
    source = Path(__file__).resolve().parent
    destination = Path.home()/'cam3_stream_relay'
    # Keep systemd template substitution unambiguous.
    if any(c.isspace() or c in '\"\\$%' for c in str(destination)):
        parser.error('Pi home path must not contain spaces or systemd escape characters.')
    destination.mkdir(exist_ok=True)
    shutil.copy2(source/'cam3_stream_relay.py', destination/'cam3_stream_relay.py')
    (destination/'relay.env').write_text('CAM3_UPSTREAM_HOST='+address+'\n', encoding='utf-8')
    template = (source/'cam3-stream-relay.service.in').read_text(encoding='utf-8')
    service = template.replace('@PI_USER@',pwd.getpwuid(os.getuid()).pw_name)
    service = service.replace('@INSTALL_DIR@',str(destination))
    generated = destination/'cam3-stream-relay.service'
    generated.write_text(service,encoding='utf-8')
    subprocess.run(['sudo','install','-m','644',str(generated),
                    '/etc/systemd/system/cam3-stream-relay.service'],check=True)
    subprocess.run(['sudo','systemctl','daemon-reload'],check=True)
    subprocess.run(['sudo','systemctl','enable','cam3-stream-relay.service'],check=True)
    subprocess.run(['sudo','systemctl','restart','cam3-stream-relay.service'],check=True)
    subprocess.run(['systemctl','is-active','cam3-stream-relay.service'],check=True)


if __name__ == '__main__':
    main()
