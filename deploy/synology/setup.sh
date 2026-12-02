#!/bin/sh
# One-shot setup on a Synology NAS with the Docker package (DSM 7.1) or Container Manager (DSM 7.2+),
# without docker compose: asks for the Discord values, writes the config files (once), builds the
# two images and (re)starts the containers. Safe to run again: existing config files are kept.
#
#   sudo -i
#   cd /volume1/docker/cs2mmt && git clone -b main https://github.com/kanghyeon01/CS2ModManagementTool
#   sh /volume1/docker/cs2mmt/CS2ModManagementTool/deploy/synology/setup.sh
#
# --config-only: write the config files and stop (no Docker).
set -eu

BASE=${CS2MMT_BASE:-/volume1/docker/cs2mmt}
REPO=${CS2MMT_REPO:-$BASE/CS2ModManagementTool}
CONFIG=${CS2MMT_CONFIG:-$BASE/config}
DATA=${CS2MMT_DATA:-$BASE/data}
CONFIG_ONLY=0
[ "${1:-}" = "--config-only" ] && CONFIG_ONLY=1

say() { printf '%s\n' "$*"; }
die() { printf '오류: %s\n' "$*" >&2; exit 1; }

[ -f "$REPO/config/controller.example.toml" ] || die "저장소가 $REPO 에 없습니다. 먼저 git clone 하세요."
if [ "$CONFIG_ONLY" = 0 ]; then
    [ "$(id -u)" = 0 ] || die "root로 실행해야 합니다 (sudo -i 후 다시 실행)."
    DOCKER=$(command -v docker || true)
    [ -n "$DOCKER" ] || [ ! -x /usr/local/bin/docker ] || DOCKER=/usr/local/bin/docker
    [ -n "$DOCKER" ] || die "docker 명령이 없습니다. 패키지 센터에서 Docker(DSM 7.1) 또는 Container Manager(DSM 7.2+)를 설치하세요."
fi

# ask PROMPT REGEX [hidden] -> $ANSWER
ask() {
    while :; do
        printf '%s: ' "$1"
        if [ "${3:-}" = hidden ]; then
            stty -echo 2>/dev/null || true
            IFS= read -r ANSWER || ANSWER=
            stty echo 2>/dev/null || true
            printf '\n'
        else
            IFS= read -r ANSWER || ANSWER=
        fi
        ANSWER=$(printf '%s' "$ANSWER" | tr -d ' \r\t')
        if printf '%s\n' "$ANSWER" | grep -Eq "$2"; then
            return 0
        fi
        say "  형식이 맞지 않습니다. 다시 입력해 주세요."
    done
}

mkdir -p "$CONFIG" "$DATA/controller" "$DATA/sentinel"

if [ -f "$CONFIG/controller.toml" ] && [ -f "$CONFIG/secrets.toml" ] && [ -f "$CONFIG/sentinel.conf" ]; then
    say "설정 파일이 이미 있습니다($CONFIG). 그대로 쓰고 컨테이너만 다시 만듭니다."
else
    say "디스코드 메모장의 값을 하나씩 붙여 넣으세요 (마우스 오른쪽 클릭 = 붙여 넣기)."
    ask "채널 ID (숫자)" '^[0-9]{15,22}$'; CHANNEL=$ANSWER
    ask "내 사용자 ID (숫자)" '^[0-9]{15,22}$'; OWNER=$ANSWER
    ask "봇 토큰 (화면에 표시되지 않습니다)" '^[A-Za-z0-9._-]{50,100}$' hidden; BOT=$ANSWER
    ask "웹후크 주소 (화면에 표시되지 않습니다)" '^https://(ptb\.|canary\.)?discord(app)?\.com/api/webhooks/[0-9]+/[A-Za-z0-9_-]+$' hidden; HOOK=$ANSWER
    ask "메인 PC 랜카드 MAC 주소 (모르면 Enter)" '^(([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2})?$'; MAC=$(printf '%s' "$ANSWER" | tr 'a-f-' 'A-F:')
    [ -n "$MAC" ] || MAC="AA:BB:CC:DD:EE:FF"
    TOKEN=$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')

    # controller.toml: the example with this NAS's values; no peer until the server is installed.
    awk -v ch="$CHANNEL" -v ow="$OWNER" -v mac="$MAC" '
        /^\[\[peers\]\]/ { skip = 1; next }
        skip && /^\[/ { skip = 0 }
        skip { next }
        /^mac = / { print "mac = \"" mac "\""; next }
        /^game_update = / { print "game_update = \"require\"       # first real run: publish only after approval (auto later)"; next }
        /^discord_channel_id = / { print "discord_channel_id = \"" ch "\""; next }
        /^discord_owner_user_id = / { print "discord_owner_user_id = \"" ow "\""; next }
        /^label = / { print "label = \"NAS\""; next }
        { print }
    ' "$REPO/config/controller.example.toml" > "$CONFIG/controller.toml"

    cat > "$CONFIG/secrets.toml" <<EOF
# Written by deploy/synology/setup.sh. Never commit or share this file.
[secrets]
api_token = "$TOKEN"
discord_bot_token = "$BOT"
discord_webhook_url = ""
github_token = ""
claude_oauth_token = ""
anthropic_api_key = ""
EOF

    sed -e "s|^api_token = .*|api_token = $TOKEN|" \
        -e "s|^wol_mac = .*|wol_mac = $MAC|" \
        -e "s|^approval = .*|approval = require|" \
        -e "s|^discord_webhook_url =.*|discord_webhook_url = $HOOK|" \
        "$REPO/sentinel/sentinel.conf.example" > "$CONFIG/sentinel.conf"
    say "설정 파일을 만들었습니다: $CONFIG"
fi

# The controller (uid 10001) reads controller.toml and secrets.toml and pulls the repository on
# !update_tool; the sentinel (uid 10002) reads sentinel.conf. Nobody else can read the secrets.
chown -R 10001 "$REPO" "$DATA/controller" 2>/dev/null || true
chown -R 10002 "$DATA/sentinel" 2>/dev/null || true
chown 10001 "$CONFIG/controller.toml" "$CONFIG/secrets.toml" 2>/dev/null || true
chown 10002 "$CONFIG/sentinel.conf" 2>/dev/null || true
chmod 600 "$CONFIG/secrets.toml" "$CONFIG/sentinel.conf"
chmod 644 "$CONFIG/controller.toml"
chmod 755 "$CONFIG"

TOKEN_NOW=$(sed -n 's/^api_token = "\(.*\)"$/\1/p' "$CONFIG/secrets.toml")
if [ "$CONFIG_ONLY" = 1 ]; then
    say "설정만 만들었습니다(--config-only)."
    exit 0
fi

say "이미지를 만듭니다 (처음엔 5~10분 걸립니다)..."
"$DOCKER" build -q -t cs2mmt-controller:local -f "$REPO/deploy/Dockerfile.controller" "$REPO" >/dev/null
"$DOCKER" build -q -t cs2mmt-sentinel:local "$REPO/sentinel" >/dev/null

for name in cs2mmt-controller cs2mmt-sentinel; do
    "$DOCKER" rm -f "$name" >/dev/null 2>&1 || true
done
"$DOCKER" run -d --name cs2mmt-controller --network host --restart unless-stopped \
    -e TZ=Asia/Seoul --log-opt max-size=10m --log-opt max-file=5 \
    -v "$REPO:/app" -v "$CONFIG:/config:ro" -v "$DATA/controller:/data" \
    cs2mmt-controller:local >/dev/null
"$DOCKER" run -d --name cs2mmt-sentinel --network host --restart unless-stopped \
    -e TZ=Asia/Seoul --log-opt max-size=5m --log-opt max-file=3 \
    -v "$REPO:/app:ro" -v "$CONFIG:/config:ro" -v "$DATA/sentinel:/data" \
    cs2mmt-sentinel:local >/dev/null

say "시작을 기다립니다..."
ok_c=0; ok_s=0; i=0
while [ $i -lt 30 ]; do
    i=$((i + 1))
    [ $ok_c = 1 ] || { curl -fsS -o /dev/null --max-time 3 http://127.0.0.1:8765/api/v1/health && ok_c=1; } || true
    [ $ok_s = 1 ] || { curl -fsS -o /dev/null --max-time 3 http://127.0.0.1:8766/api/v1/health && ok_s=1; } || true
    [ $ok_c = 1 ] && [ $ok_s = 1 ] && break
    sleep 3
done
[ $ok_c = 1 ] && say "컨트롤러: 동작 중 (포트 8765)" || { say "컨트롤러: 응답 없음. 로그:"; "$DOCKER" logs --tail 30 cs2mmt-controller; }
[ $ok_s = 1 ] && say "감시기: 동작 중 (포트 8766)" || { say "감시기: 응답 없음. 로그:"; "$DOCKER" logs --tail 30 cs2mmt-sentinel; }

say ""
say "PC 설치 때 필요한 공유 API 토큰입니다. 메모장에 복사해 두세요 (남에게 보이지 마세요):"
say "  $TOKEN_NOW"
say "디스코드 채널에 !status 를 보내 봇이 답하는지 확인하세요."
