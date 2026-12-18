# Optional Steam Module

이 폴더의 파일들은 원본 Steamworks.NET 연동 코드(Steam SDR 전송, Steam 로비 방 목록, WebAPI 티켓, 클라우드 저장소, 글로벌 채팅, 통계)를 `LockstepKit.Optional.Steam` 네임스페이스로 정리해 보관한 **선택적 참고 모듈**입니다.

- 기본 `.NET` 솔루션(`LockstepKit.sln`) 빌드에는 포함되지 않습니다.
- 실제 Steam 배포 빌드에 연동할 때 `Steamworks.NET`(및 사용 중인 게임 엔진의 라이프사이클 래퍼)을 추가한 뒤 필요한 파일만 프로젝트에 편입해 사용하세요.
- `SteamTransport`는 `LockstepKit.Protocol.Transport.ITransport`를 구현하도록 설계되어 있어, 상위 락스텝·프로토콜 계층을 수정하지 않고 `LiteNetLibTransport`와 교체할 수 있습니다.
