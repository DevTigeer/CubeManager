# 매장 PC 로그 원격 확인 (텔레그램 `/로그` → 암호화 업로드)

> v0.3.34~. 매장 PC에 접근하지 않고 개발 맥에서 매장 로그를 받아 본다.

## 흐름

```
휴대폰 텔레그램 /로그
  → 매장 앱: 예약 사이트 접속 진단 + 로그 전체(최대 7일) zip + info.txt
  → 공개키로 암호화(.cmlog) → 비공개 저장소 DevTigeer/cubemanager-logs 의 logs/ 에 업로드
  → 채팅방에 진단 결과 + 로그 파일도 전송
개발 맥: tools/fetch-store-logs.sh → 내려받기 + 개인키로 복호화 → ~/Downloads/cube-store-logs/<업로드명>/
```

## 구성 요소

| 항목 | 위치 |
|---|---|
| 업로드 서비스 | `src/CubeManager.Core/Services/LogUploadService.cs` (공개키 상수 포함) |
| 텔레그램 명령 | `src/CubeManager.Telegram/Commands/LogCommandHandler.cs` |
| 로그 저장소 | `DevTigeer/cubemanager-logs` (private, Actions 비활성) |
| 업로드 토큰 | GitHub Secret `LOG_UPLOAD_TOKEN` → 릴리스 빌드 시 `-p:LogUploadToken` 으로 어셈블리 메타데이터에 주입 |
| 개인키 | 개발 맥 `~/.config/cubemanager-logkey/private.pem` (저장소에 절대 커밋 금지) |
| 복호화 스크립트 | `tools/fetch-store-logs.sh` (`--list`, `<파일명>` 지원) |

## 보안 설계

- CubeManager 저장소와 설치파일은 **공개**라서, 설치파일에 든 업로드 토큰은 누구나 꺼낼 수 있다고 가정한다.
- 그래서 로그는 **공개키로만 암호화**해서 올린다. 토큰이 새도 로그 내용은 못 읽는다 (최악의 경우 로그 저장소에 쓰레기 파일 추가/삭제).
- 토큰은 fine-grained, **cubemanager-logs 저장소 하나 + Contents 읽기/쓰기만**. Workflows 권한이 없어 Actions 악용 불가 (저장소 Actions도 꺼 둠).
- 암호 형식: `"CML1"(4) | RSA-3072 OAEP-SHA256으로 감싼 AES-256 키(384) | IV(16) | AES-256-CBC(PKCS7) 암호문`.

## 토큰 만들기 / 교체

1. GitHub → Settings → Developer settings → Personal access tokens → **Fine-grained tokens** → Generate new token
2. Repository access: **Only select repositories → `cubemanager-logs`**
3. Permissions → Repository permissions → **Contents: Read and write** (나머지 전부 No access)
4. 만료: 가능한 가장 긴 기간
5. 개발 맥에서: `gh secret set LOG_UPLOAD_TOKEN -R DevTigeer/CubeManager` (토큰 붙여넣기)
6. **새 버전 태그 푸시** — 토큰은 빌드 시점에 들어가므로 교체 후에는 릴리스가 필요하다.

토큰 만료/폐기 시 `/로그` 응답에 `⚠️ 개발자 업로드 업로드 실패 (HTTP 401)` 이 뜬다. 채팅방 파일 전송은 계속 동작한다.

## 키 분실 / 교체

개인키를 잃으면 기존 업로드는 복호화 불가. 새 키쌍을 만들고(`openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072`),
`LogUploadService.PublicKeyPem` 을 교체한 뒤 릴리스한다. RSA 크기를 바꾸면 스크립트의 `WRAPPED_LEN` 도 맞춘다.
