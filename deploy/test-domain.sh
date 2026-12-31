#!/usr/bin/env bash
# Throwaway Active Directory domain (Samba) for the directory tests. Run as root inside the project's WSL distro:
#   test-domain.sh start     create it if needed, start it, and write its details to /root/beacon-ad/env
#   test-domain.sh stop
#   test-domain.sh reset     stop and delete it
# It lives in its own network namespace, so it cannot clash with, or be reached by, anything outside this distro.
set -euo pipefail
dir=/root/beacon-ad; ns=beacon-ad; ip=10.77.0.2; conf=$dir/etc/smb.conf
running() { [ -f $dir/pid ] && kill -0 "$(cat $dir/pid)" 2>/dev/null; }
stop() { if running; then kill "$(cat $dir/pid)"; for _ in $(seq 20); do running || break; sleep .5; done; fi; rm -f $dir/pid; }
tool() { samba-tool "$@" -s $conf >/dev/null; }

create() {
  mkdir -p $dir
  password() { echo "Aa1-$(head -c 18 /dev/urandom | base64 | tr -d '/+=')"; }
  local admin reader user; admin=$(password); reader=$(password); user=$(password)
  ip netns exec $ns samba-tool domain provision --targetdir=$dir --realm=BEACON.TEST --domain=BEACONTEST --server-role=dc \
    --dns-backend=NONE --host-name=dc1 --host-ip=$ip --adminpass="$admin" --option="interfaces=lo $ip" --option="bind interfaces only=yes" >$dir/provision.log 2>&1 \
    || { tail -20 $dir/provision.log >&2; exit 1; }
  sed -i '/^\[global\]/a\	server services = ldap, cldap, kdc, winbindd, drepl\n\ttls keyfile = '$dir'/dc.key\n\ttls certfile = '$dir'/dc.crt\n\ttls cafile = '$dir'/ca.crt' $conf
  ( cd $dir; umask 077
    openssl req -x509 -newkey rsa:2048 -nodes -keyout ca.key -out ca.crt -days 3650 -subj "/DC=test/DC=beacon/CN=beacon-test-CA" -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign,cRLSign
    for n in dc renewed; do openssl req -newkey rsa:2048 -nodes -keyout $n.key -subj "/CN=dc1.beacon.test" -out $n.csr
      printf 'subjectAltName=DNS:dc1.beacon.test\nextendedKeyUsage=serverAuth\n' | openssl x509 -req -in $n.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 825 -extfile /dev/stdin -out $n.crt; done ) 2>/dev/null
  tool user create svc-beacon "$reader"
  for u in alice olga vera nobody leaver; do tool user create $u "$user" --given-name=${u^} --surname=Tester; done
  for g in Beacon-Admins Beacon-Operators Beacon-Viewers IT-Staff Lab-PCs All-Lab; do tool group add $g; done
  tool group addmembers IT-Staff alice; tool group addmembers Beacon-Admins IT-Staff   # alice is an administrator through a nested group
  tool group addmembers Beacon-Operators olga; tool group addmembers Beacon-Viewers olga,vera,leaver
  tool ou add "OU=Workstations"; tool ou add "OU=Lab,OU=Workstations"
  tool computer create AD-PC1 --computerou="OU=Lab,OU=Workstations"; tool computer create AD-PC2 --computerou="OU=Workstations"
  tool computer create AD-STALE --computerou="OU=Workstations"; tool computer create AD-OFF
  tool group addmembers Lab-PCs 'AD-PC1$'; tool group addmembers All-Lab Lab-PCs
  python3 - $dir <<'P'
import base64, ssl, subprocess, sys, time
d = sys.argv[1]; base = "DC=beacon,DC=test"
ca = base64.b64encode(ssl.PEM_cert_to_DER_cert(open(d + "/ca.crt").read())).decode()
now = int((time.time() + 11644473600) * 10**7); day = 864000000000
ldif = f"""dn: CN=beacon-test-CA,CN=Certification Authorities,CN=Public Key Services,CN=Services,CN=Configuration,{base}
changetype: add
objectClass: certificationAuthority
cACertificate:: {ca}
authorityRevocationList:: AA==
certificateRevocationList:: AA==

"""
for dn, logon, control in [("CN=AD-PC1,OU=Lab,OU=Workstations", now - day, 4096), ("CN=AD-PC2,OU=Workstations", now - 3 * day, 4096),
                           ("CN=AD-STALE,OU=Workstations", now - 400 * day, 4096), ("CN=AD-OFF,CN=Computers", now - day, 4098)]:
    ldif += f"dn: {dn},{base}\nchangetype: modify\nreplace: lastLogonTimestamp\nlastLogonTimestamp: {logon}\n-\nreplace: userAccountControl\nuserAccountControl: {control}\n-\nreplace: operatingSystem\noperatingSystem: Windows 11 Pro\n\n"
open(d + "/data.ldif", "w").write(ldif)
subprocess.run(["ldbmodify", "-H", d + "/private/sam.ldb", "--relax", "--configfile=" + d + "/etc/smb.conf", d + "/data.ldif"], check=True, stdout=subprocess.DEVNULL)
P
  (umask 077; printf 'BEACON_TEST_AD=%s\nBEACON_TEST_AD_READER=%s\nBEACON_TEST_AD_USER=%s\n' $ip "$reader" "$user" > $dir/env)
}

case "${1:-start}" in
  start)
    command -v samba-tool >/dev/null && command -v ldbmodify >/dev/null || { echo "Install the samba, samba-ad-dc, samba-ad-provision and ldb-tools packages first." >&2; exit 1; }
    if ! ip netns list | grep -qw $ns; then
      ip netns add $ns; ip link add beacon-ad0 type veth peer name eth0 netns $ns
      ip addr add 10.77.0.1/24 dev beacon-ad0; ip link set beacon-ad0 up
      ip -n $ns addr add $ip/24 dev eth0; ip -n $ns link set eth0 up; ip -n $ns link set lo up
    fi
    [ -f $dir/env ] || { stop; rm -rf $dir; create; }
    running || { ip netns exec $ns setsid samba -F --no-process-group -s $conf >$dir/samba.log 2>&1 </dev/null & echo $! > $dir/pid; }
    for _ in $(seq 40); do timeout 1 bash -c "</dev/tcp/$ip/636" 2>/dev/null && { echo "Test domain ready at $ip"; exit 0; }; sleep .5; done
    echo "The test domain did not start. See $dir/samba.log" >&2; exit 1 ;;
  stop) stop ;;
  reset) stop; rm -rf $dir; ip netns del $ns 2>/dev/null || true ;;
esac
