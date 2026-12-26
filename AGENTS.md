---
description: LockstepKit.Playtest 빌드, 용량 확인, 스샷/영상 촬영 및 Google Drive 업로드·공유 표준 루틴
---

# LockstepKit.Playtest 빌드 · 촬영 · 업로드 워크플로우

이 저장소에서 Playtest 변경 사항을 배포·공유할 때는 아래 표준 루틴을 따른다.

## 1. Release 빌드 및 ZIP 패키징
- 샌드박스 환경에서 `dotnet build` 실행 시 텔레메트리/MSBuild 서버 오류를 피하려면 아래 옵션을 사용한다:
  ```powershell
  $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
  dotnet build samples\LockstepKit.Playtest\LockstepKit.Playtest.csproj -c Release --no-restore --disable-build-servers -m:1 /nodeReuse:false -v:minimal
  ```
- 배포 ZIP(`LockstepKit_Playtest_Hunters8P_StarCraft.zip`)은 `samples\LockstepKit.Playtest\bin\Release\net10.0-windows`의 실행 파일(`.exe`, `.dll`, `.json`)만 묶어 경량(약 500~700 KB)으로 유지한다(`.pdb`, `.xml` 제외).

## 2. 스크린샷 / 하이라이트 영상 촬영
- **자동 스샷 캡처**:
  ```powershell
  samples\LockstepKit.Playtest\bin\Release\net10.0-windows\LockstepKit.Playtest.exe --capture <캡처폴더>
  ```
- **전투 하이라이트 영상 녹화 (프레임 캡처 → H.264 MP4 인코딩)**:
  ```powershell
  samples\LockstepKit.Playtest\bin\Release\net10.0-windows\LockstepKit.Playtest.exe --record-battle <프레임폴더>
  powershell -ExecutionPolicy Bypass -File scripts\encode_highlights_mp4.ps1 -FramesDir <프레임폴더> -OutMp4 <출력.mp4> -Fps 20
  ```
  - 임시 프레임 폴더와 출력 파일은 스크래치 디렉터리(`scratch/`) 또는 임시 경로에 생성하고, 저장소 루트에 대용량 바이너리를 커밋하지 않는다.

## 3. 용량 확인 및 Google Drive 업로드·공유
- 업로드 전 로컬 산출물 크기(ZIP / MP4)와 드라이브 잔여 용량(`gdrive readonly quota`)을 반드시 확인해 보고한다.
- 대상 Google Drive 폴더: `lockstep` (`1VkLv1C_S_cnMdfN1ZAUvp8iN38ZVbCH8`)
- 기존 공유 파일은 `gdrive mutate update`로 덮어써 링크/ID를 유지한다 (신규 파일이 필요할 때만 `gdrive mutate upload --parent 1VkLv1C_S_cnMdfN1ZAUvp8iN38ZVbCH8`):
  - **빌드 ZIP**: `LockstepKit_Playtest_Hunters8P_StarCraft.zip` — File ID: `1vu7XHfojieK0Iq6oYm1xPofoZAhpNAXI`
  - **하이라이트 영상**: `LockstepKit_Battle_Highlights_3min.mp4` — File ID: `1pWn0Odou79rY1Y3vAmT6-2rk-K2NEMY1`
- 업로드 완료 후 파일 크기, Drive 용량 현황, 그리고 각 파일의 Drive 링크(`https://drive.google.com/file/d/<FILE_ID>/view`)를 사용자에게 공유한다.
