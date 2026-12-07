#!/usr/bin/env bash
# 매장 PC가 텔레그램 /로그 로 올린 암호화 로그(.cmlog)를 내려받아 복호화한다.
#
#   tools/fetch-store-logs.sh              # 가장 최근 업로드
#   tools/fetch-store-logs.sh --list       # 업로드 목록
#   tools/fetch-store-logs.sh <파일명>      # 특정 업로드
#
# 필요: gh (DevTigeer 로그인), openssl, unzip
# 개인키: ~/.config/cubemanager-logkey/private.pem (CUBE_LOG_KEY 로 변경 가능)
# 형식은 LogUploadService.cs 주석 참조: "CML1"(4) | wrapped AES key(384) | IV(16) | AES-256-CBC
set -euo pipefail

REPO="DevTigeer/cubemanager-logs"
KEY="${CUBE_LOG_KEY:-$HOME/.config/cubemanager-logkey/private.pem}"
OUT_ROOT="${CUBE_LOG_OUT:-$HOME/Downloads/cube-store-logs}"
WRAPPED_LEN=384   # RSA-3072

list() {
  # logs/ 폴더가 아직 없으면(업로드 0건) gh가 404 본문을 stdout에 찍으므로 실패 시 출력 버림
  local out
  if out=$(gh api "repos/$REPO/contents/logs" --jq '[.[] | select(.name | endswith(".cmlog")) | .name] | sort | .[]' 2>/dev/null); then
    printf '%s\n' "$out" | grep -E '\.cmlog$' || true
  fi
}

if [[ "${1:-}" == "--list" ]]; then list; exit 0; fi

name="${1:-$(list | tail -1)}"
[[ -n "$name" ]] || { echo "업로드된 로그가 없습니다." >&2; exit 1; }
[[ -f "$KEY" ]] || { echo "개인키 없음: $KEY" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

gh api -H "Accept: application/vnd.github.raw" "repos/$REPO/contents/logs/$name" > "$work/blob"
[[ "$(dd if="$work/blob" bs=1 count=4 status=none)" == "CML1" ]] || { echo "형식 오류: $name" >&2; exit 1; }

# 파이프(tail | head)는 큰 파일에서 SIGPIPE로 pipefail에 걸리므로 dd로 자른다
dd if="$work/blob" of="$work/wrapped" bs=1 skip=4 count="$WRAPPED_LEN" status=none
dd if="$work/blob" of="$work/iv" bs=1 skip=$((4 + WRAPPED_LEN)) count=16 status=none
tail -c +$((5 + WRAPPED_LEN + 16)) "$work/blob" > "$work/cipher"

openssl pkeyutl -decrypt -inkey "$KEY" -in "$work/wrapped" -out "$work/key" \
  -pkeyopt rsa_padding_mode:oaep -pkeyopt rsa_oaep_md:sha256 -pkeyopt rsa_mgf1_md:sha256
openssl enc -d -aes-256-cbc \
  -K "$(xxd -p -c 256 "$work/key")" -iv "$(xxd -p -c 256 "$work/iv")" \
  -in "$work/cipher" -out "$work/logs.zip"

dest="$OUT_ROOT/${name%.cmlog}"
mkdir -p "$dest"
unzip -oq "$work/logs.zip" -d "$dest"
echo "$dest"
