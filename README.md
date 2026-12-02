# NurseLink (데모)

차팅 간호사 ↔ 액팅 간호사 사이의 음성 업무 전달 프로그램.
소리쳐 부르거나 스테이션까지 뛰어오는 대신, 블루투스 헤드셋에 대고 말하면 상대 화면에 업무 카드로 뜹니다.

## 동작 흐름

1. 로그인 → 역할(차팅/액팅) 선택 → 연결 방식 선택 → 시작
2. **F9를 누른 채로 말하기** → 화면 우측 상단 Siri 형태 창에 실시간 전사 표시
3. 키를 떼면 최종 전사 → **보내기** / 글 블럭 **더블클릭으로 수정** (Enter 보내기, Esc 수정 취소) / ▶ 내 녹음 듣기
4. 상대 PC: 알림음 + 우측 상단에 카드가 **확인을 누를 때까지 계속 쌓임** (60초마다 다시 알림), **▶ 원본 듣기**로 녹음 원본 재생
5. 모든 업무는 양쪽이 공유하는 칸반 보드에 표시: **미확인 → 확인·아직 못 함 → 완료 / 취소**
   (카드 버튼, 드래그 앤 드롭, 우클릭 메뉴로 상태 변경)
6. 보드 창의 X를 눌러도 꺼지지 않고 **시계 옆 알림 영역 아이콘**으로 숨어서 계속 알림을 받음
   (아이콘 클릭 = 보드 열기, 우클릭 = 음성 테스트 / 종료, 미확인 업무가 있으면 빨간 점)
8. **설정 (⚙ 옵션 → 설정, 또는 트레이 메뉴)**: 마이크 / 말하기 방식(키보드 단축키 ↔ 마이크 PTT 버튼) / Claude 다듬기 + API 키.
   마이크 PTT 모드는 "버튼 등록"으로 버튼을 한 번 눌러 등록 — 꾹 누르면 떼는 순간 끝, 딸깍형 버튼이면 눌러서 시작·다시 눌러서 끝 (자동 판별).
   설정은 실행 폴더의 `usersettings.json` 에 저장되고, Claude API 키는 Windows DPAPI로 암호화돼 이 PC·이 계정에서만 풀립니다.
9. **Claude 다듬기**: 전사 → Claude Haiku(`claude-haiku-5-5`)로 군말 제거·용어 교정 → 치환 사전 → 확인 화면. 원문은 확인 화면과 카드에 함께 표시. 실패하거나 6초 넘게 걸리면 원문 그대로.
10. 칸반 카드는 드래그하면 마우스를 따라오고, 같은 칸 안에서도 위아래로 옮겨 **우선순위**를 바꿀 수 있음 (파란 선 = 놓일 위치). 버튼으로 상태를 바꾸면 그 칸 맨 위로.
7. **음성 테스트 (디버그)**: 로그인 화면 또는 ⚙ 옵션 → 마우스로 시작/정지, 그 사이 음성을 실시간 전사 (어디에도 전송 안 함)

## 실행

```powershell
cd $HOME\Desktop\NurseLink
dotnet run --project src\NurseLink
```

- **호스트 PC 1대**: "이 PC가 호스트"로 시작 → 로그인 화면에 보이는 IP를 다른 PC에 알려줌
  (처음 실행 시 Windows 방화벽 허용 창이 뜨면 **개인 네트워크 허용**)
- **나머지 PC**: "다른 PC(호스트)에 접속" + 호스트 IP 입력
- 한 PC에서 시연하려면 exe를 두 번 실행해서 하나는 호스트, 하나는 `127.0.0.1` 로 접속

데모 계정 (비밀번호 모두 `1234`, 아이디를 치면 역할이 자동 선택됨):
`chart` 간호사(차팅) · `acting` 간호사(액팅) · `trans` 이송기사 · `aide` 간호조무사 · `carer` 간병사 · `helper` 요양보호사

### 디버그: 전체 계정 로그인
로그인 화면 아래 **🧪 디버그: 전체 계정 로그인** → 6개 역할에 한꺼번에 로그인, 각자 보드가 화면에 3×2 바둑판으로 뜸.
말하기 버튼은 마지막으로 클릭한 보드 중 음성이 켜진 사용자에게 감.

### 음성 인식 on/off
⚙ 옵션 → 설정 → "음성 인식 사용"에서 역할별로 켜고 끔. 기본값은 차팅만 켜짐.

### 댓글
카드의 💬 버튼 → 추가로 물어볼 것·메모 등록. 내가 보냈거나 내가 담당인 업무에 다른 사람이 댓글을 달면 알림음.

### AI 보드 조작 (Claude 키 필요)
음성 한 마디를 "새 업무 / 기존 업무 완료·확인·취소 / 기존 업무에 댓글"로 나눔. 예: 액팅이
"1205호 풀바이탈 완료했습니다. 조무사님 1205호 시트 좀 갈아주세요" → 차팅이 보낸 바이탈 업무는 ✅완료, 시트 교체는 ➕새 업무(간호조무사).
확인 화면에서 체크한 항목만 실행되고, 새 업무는 우클릭으로 담당 수정. 글을 고치고 Enter 를 누르면 다시 분석.

### 담당 자동 배정
- Claude 키가 있으면 메시지마다 Haiku가 다듬기와 함께 담당 역할을 정함 (1순위 + 2순위, 여러 명 가능).
  예: 이송 → 이송기사 + 간호조무사(2순위), 소변통 → 간병사·요양보호사 + 간호조무사(2순위).
- 애매하면 카드에 주황 테두리 + "⚠ 배정 확인 필요". 카드 우클릭 → 역할 체크로 넣고 빼기 / "이 배정이 맞아요".
- 역할 정의와 배정 규칙은 `src/NurseLink/Stt/TranscriptRefiner.cs` 의 `Instructions` 에 있음.
- 카드 오른쪽 위 휘장(누운 평행사변형) = 담당 역할 색. 작고 흐린 휘장 = 2순위. 상단 범례 참고.

## ElevenLabs API 키

`src/NurseLink/appsettings.local.json` 파일을 만들고 (git에 안 올라감):

```json
{ "ElevenLabsApiKey": "sk_..." }
```

또는 환경변수 `ELEVENLABS_API_KEY`. 키가 없으면 녹음만 하고 글은 직접 입력하는 모드로 동작합니다.

## 설정 (`appsettings.json`)

| 키 | 기본값 | 설명 |
|---|---|---|
| `SttModel` | `scribe_v3_live` | `scribe_v2_realtime` 로도 바꿀 수 있음 |
| `LanguageCode` | `ko` | |
| `PushToTalkKey` | `F9` | WPF Key 이름. 헤드셋 버튼은 보통 `MediaPlayPause` |
| `PushToTalkMode` | `Hold` | `Hold` = 누르는 동안 / `Toggle` = 눌러 시작·다시 눌러 끝 (헤드셋 버튼용) |
| `ServerPort` | `5080` | 호스트 포트 |
| `ReminderSeconds` | `60` | 미확인 업무 재알림 주기 |
| `MaxKeyterms` | `100` | 용어 주입 최대 개수 |

**용어 주입**: `src/NurseLink/keyterms.txt` 에 한 줄에 하나씩 (V/S, BST, NPO …). 용어 주입은 ElevenLabs에서 추가 요금이 붙습니다.

**치환 사전**: `src/NurseLink/replacements.txt` — 전사 후 글자를 바꿈 (`폴리 => Foley(소변줄)`, `^액팅쌤 => (삭제)`).
실행 중에는 `NurseLink.exe` 옆의 같은 파일을 고치면 다음 전사부터 바로 반영됩니다. 원문은 카드에 "전사 원문"으로 남습니다.

## 구조

```
src/NurseLink/
  Server/   HostServer(Kestrel 내장) · NurseHub(SignalR) · TaskStore(data/tasks.json)
  Client/   LinkClient — 허브 연결, 음성 업로드/다운로드
  Stt/      ScribeRealtimeClient — ElevenLabs Realtime WebSocket 직접 구현 (manual commit)
  Audio/    MicRecorder(16kHz mono PCM) · AudioPlayer · Chime
  Input/    PushToTalkHook — 전역 키보드 훅 (다른 프로그램 사용 중에도 동작)
  ViewModels/ BoardViewModel(칸반) · VoiceComposer(음성 입력 상태 머신)
  Views/    LoginWindow · MainWindow(칸반) · OverlayWindow(우측 상단 투명 창)
```

호스트 데이터(업무 목록, 원본 음성 wav)는 실행 폴더의 `data/` 에 저장됩니다.

## 데모라서 생략한 것

인증·암호화(HTTP 평문), 계정 DB, 환자 정보 보호(PHI), 데이터 보관 기간 정책. 실제 병동 도입 전에는 반드시 필요합니다.

## 모바일 페이지 (GitHub Pages · 상태 변경 전용)

휴대폰 브라우저에서 칸반을 보고 **상태만** 바꿀 수 있습니다 (확인 / 시작 / 완료 / 취소 / 다시 열기). 음성·업무 만들기·댓글·삭제는 PC 에서만.

```
[휴대폰: docs/index.html]  ⇄  클라우드 MQTT (wss)  ⇄  [호스트 PC: Server/MobileBridge]  ⇄  보드
```

- 판정은 호스트가 합니다 (PC 보드와 같은 규칙). 호스트가 꺼져 있으면 휴대폰은 마지막 보드만 보여 줍니다.
- 토픽: `{prefix}/board`(보드, retained) · `{prefix}/host`(online/offline) · `{prefix}/cmd`(명령) · `{prefix}/reply/{clientId}`(결과)

**설정 순서**
1. HiveMQ Cloud(무료 Serverless)에서 클러스터를 만들고, Access Management 에서 계정 2개(호스트용·휴대폰용)를 만듭니다.
2. 호스트 PC 의 `src/NurseLink/appsettings.local.json` (git 제외)에 추가:
   ```json
   "MqttHost": "xxxxxxxx.s1.eu.hivemq.cloud",
   "MqttPort": 8883,
   "MqttUsername": "호스트용 계정",
   "MqttPassword": "호스트용 비밀번호"
   ```
   호스트로 로그인하면 보드 머리말에 `📱 모바일 연결됨` 이 뜹니다.
3. GitHub 저장소 Settings → Pages → Branch `main` / 폴더 `/docs` 로 게시.
4. 휴대폰에서 페이지를 열고 처음 한 번 브로커 주소(`wss://xxxxxxxx.s1.eu.hivemq.cloud:8884/mqtt`)와 휴대폰용 계정을 넣습니다. 이 기기 브라우저에만 저장됩니다.
