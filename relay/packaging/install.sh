#!/usr/bin/env bash
# 파란전화기 중계 서버 설치 (Linux, systemd)
#   sudo ./install.sh [포트]
# - /opt/bluephone-relay 에 설치, 전용 계정(bluephone-relay)으로 실행
# - systemd 서비스로 등록해 부팅 시 자동 시작, 문제가 생기면 자동 재시작
# - 기록(로그)은 남기지 않음 (서비스 출력도 저장하지 않도록 StandardOutput=null)
# - 자동 업데이트: GitHub 에 새 버전이 올라오면 스스로 받아 바꾸고 다시 시작 (relay.json 의 autoUpdate 로 끄기)
set -euo pipefail

PORT="${1:-9650}"
DIR=/opt/bluephone-relay
HERE="$(cd "$(dirname "$0")" && pwd)"

if [ "$(id -u)" -ne 0 ]; then echo "root 권한이 필요합니다: sudo $0 $*"; exit 1; fi
case "$PORT" in ''|*[!0-9]*) echo "포트는 숫자여야 합니다."; exit 1;; esac

id bluephone-relay >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin bluephone-relay
install -d -m 755 "$DIR"
install -m 755 "$HERE/BluePhoneRelay" "$DIR/BluePhoneRelay"

# 설정 파일 저장 (없으면 새 접속 키를 만들고, 있으면 키는 그대로 두고 포트만 바꿈)
NEWKEY=0; [ -f "$DIR/relay.json" ] || NEWKEY=1
"$DIR/BluePhoneRelay" --config "$DIR/relay.json" --port "$PORT" --init >/dev/null
# 자동 업데이트가 실행 파일을 바꿀 수 있도록 설치 폴더는 서비스 계정 소유로
chown -R bluephone-relay:bluephone-relay "$DIR"
chmod 600 "$DIR/relay.json"

install -m 644 "$HERE/bluephone-relay.service" /etc/systemd/system/bluephone-relay.service
systemctl daemon-reload
systemctl enable bluephone-relay >/dev/null 2>&1
systemctl restart bluephone-relay

# 방화벽 (있으면)
if command -v ufw >/dev/null 2>&1 && ufw status | grep -q "Status: active"; then ufw allow "$PORT/tcp" >/dev/null; fi
if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
  firewall-cmd --permanent --add-port="$PORT/tcp" >/dev/null && firewall-cmd --reload >/dev/null
fi

sleep 1
echo "설치 완료: $DIR (포트 $PORT)"
echo "상태 확인: curl http://localhost:$PORT/health"
"$DIR/BluePhoneRelay" --config "$DIR/relay.json" --health || echo "※ 아직 시작 중이거나 문제가 있습니다: systemctl status bluephone-relay"
if [ "$NEWKEY" = 1 ]; then
  echo
  echo "★ 접속 키 (파란전화기 설정 › 중계 서버에 넣으세요):"
  grep -o '"key"[^,]*' "$DIR/relay.json" | sed -E 's/.*: *"(.*)"/   \1/'
fi
