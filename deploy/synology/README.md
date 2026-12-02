# 시놀로지 NAS에 설치하기

## 가장 빠른 방법: 설치 스크립트 (DSM 7.1의 Docker 패키지, DSM 7.2+의 Container Manager 모두)

1. 패키지 센터에서 **Docker**(DSM 7.1) 또는 **Container Manager**(DSM 7.2 이상)와 **Git Server**를 설치합니다.
2. 제어판 → 터미널 및 SNMP → SSH 서비스 활성화. PC의 PowerShell에서 `ssh <NAS 관리자 계정>@<NAS IP>`.
3. 아래를 차례로 실행합니다. 스크립트가 디스코드 값(채널 ID, 내 사용자 ID, 봇 토큰, 웹후크 주소)과
   PC의 MAC 주소를 묻고, 설정 파일을 만들고, 컨트롤러와 C 감시기 컨테이너를 띄운 뒤, PC 설치에 쓸
   공유 API 토큰을 보여 줍니다. 다시 실행해도 설정 파일은 지우지 않습니다.
   ```
   sudo -i
   mkdir -p /volume1/docker/cs2mmt && cd /volume1/docker/cs2mmt
   git clone -b main https://github.com/kanghyeon01/CS2ModManagementTool
   sh CS2ModManagementTool/deploy/synology/setup.sh
   ```
4. 디스코드 채널에 `!status`를 보내 봇이 답하는지 확인합니다.

첫 실행은 게임 업데이트 배포도 승인 후에 하도록(`[approval] game_update = "require"`) 설정됩니다.
무인으로 돌릴 때는 `/volume1/docker/cs2mmt/config/controller.toml`에서 `"auto"`로 바꾸고 스크립트를 다시 실행합니다.

## A. Container Manager가 되는 모델 (권장)

Plus 시리즈(x86)와 DSM 7.2의 일부 J 시리즈(ARM64)에서 Container Manager를 쓸 수 있습니다.
이미지는 amd64·arm64를 모두 지원합니다.

1. File Station에 `docker/cs2mmt/config`, `docker/cs2mmt/data/controller`, `docker/cs2mmt/data/sentinel` 폴더를 만듭니다.
2. `config` 폴더에 다음 파일을 넣습니다.
   - `controller.toml` (`config/controller.example.toml`을 고쳐서), `secrets.toml`
     (모드 목록 `mods.toml`은 저장소 안의 것을 그대로 씁니다)
   - `sentinel.conf` (`sentinel/sentinel.conf.example`을 고쳐서)
3. 이 저장소를 NAS에 **git으로** 받습니다(Package Center의 Git Server 패키지가 `git`을 설치합니다).
   zip으로 받으면 `!update_tool`이 동작하지 않습니다.
   ```
   cd /volume1/docker/cs2mmt && git clone -b main https://github.com/kanghyeon01/CS2ModManagementTool
   ```
4. Container Manager → 프로젝트 → 생성에서 경로를 이 저장소의 `deploy` 폴더로 지정하고
   `docker-compose.yml`을 사용합니다. `.env.example`을 `.env`로 복사해 `REPO_DIR`(받은 저장소),
   `CONFIG_DIR`, `DATA_DIR`을 위 폴더(예: `/volume1/docker/cs2mmt/config`)로 맞춥니다.
   컨테이너가 이미지에 든 코드가 아니라 이 저장소를 그대로 쓰므로, 이후 업데이트는 `!update_tool`뿐입니다.
5. 컨테이너는 보안을 위해 일반 사용자(10001, 10002)로 돕니다. `data` 폴더에 쓰기 권한이 필요하므로
   SSH에서 한 번 실행합니다.
   ```
   sudo chown -R 10001 /volume1/docker/cs2mmt/CS2ModManagementTool   # !update_tool이 git pull 할 수 있게
   sudo chown -R 10001 /volume1/docker/cs2mmt/data/controller
   sudo chown -R 10002 /volume1/docker/cs2mmt/data/sentinel
   sudo chmod 644 /volume1/docker/cs2mmt/config/*.toml /volume1/docker/cs2mmt/config/sentinel.conf
   ```
   (`secrets.toml`, `sentinel.conf`은 컨테이너가 읽어야 하므로 644이되, NAS 계정 공유 설정으로
   다른 사람이 볼 수 없는 폴더에 두세요.)
6. `network_mode: host`가 필요합니다(WoL 브로드캐스트). Container Manager가 경고를 보여도 그대로 둡니다.

## B. Container Manager가 없는 모델

Package Center에서 **Python 3.9** 패키지를 설치하면 컨트롤러가 그대로 돕니다(이 도구는
3.9 호환이고 외부 패키지가 필요 없습니다).

- 컨트롤러: 제어판 → 작업 스케줄러 → 생성 → 트리거된 작업 → 사용자 정의 스크립트,
  이벤트 "부트업", 사용자 root:
  ```
  cd /volume1/cs2mmt && /var/packages/Python3.9/target/usr/bin/python3.9 -m cs2mmt controller run --config /volume1/cs2mmt/config/controller.toml >> /volume1/cs2mmt/data/controller.out 2>&1 &
  ```
- C 감시기: 정적 바이너리를 다른 PC에서 만들어(`docker build --target export -o out sentinel/`)
  `/volume1/cs2mmt/bin/cs2mmt-sentinel`로 복사한 뒤, 같은 방식으로 부트업 작업을 등록합니다.
  ```
  /volume1/cs2mmt/bin/cs2mmt-sentinel --config /volume1/cs2mmt/config/sentinel.conf >> /volume1/cs2mmt/data/sentinel.out 2>&1 &
  ```
  (DSM에는 curl이 기본으로 있습니다.)
- 프로세스가 죽었을 때 다시 띄우도록 같은 스크립트를 "예약된 작업"(10분마다)으로 하나 더
  등록합니다. `deploy/synology/keepalive.sh`가 이미 떠 있으면 아무것도 하지 않습니다.
