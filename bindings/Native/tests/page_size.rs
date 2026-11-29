//! 관계형·고정형 회귀. 화면 쪽 크기를 레이어 트리와 비교하고 구역 번호, 오류, 트리 생성 횟수를 검사한다.
//! 주석 갱신 2026-11-29T22:32:55+09:00. 직전 파일 변경 커밋 62e25c2c19bb33f519ee11d1dfd83b8dcb51c5ac (2026-11-29T14:03:16+09:00).
//!
//! 근거는 `bindings/README.md`의 「지속 문서 세션 (P51)」과 아래 원본의 `Contents/section*.xml`이다.
//! 2026-11-29에 네이티브 코어 `fe49fe0f33`에서 빈 문서 1쪽과 다음 HWPX의 모든 쪽을 확인했다.
//! - `samples/hwpx/landscape-001.hwpx`의 1쪽은 `hp:pagePr landscape="NARROWLY"`이며 화면 폭이 높이보다 크다.
//! - `samples/semanticist21-20261124-rework/two-sections-2020.hwpx`에는 section0.xml과 section1.xml이 있다.
//!   4쪽의 0부터 시작하는 구역 번호는 차례로 0, 0, 1, 1이다.
//!
//! 세 입력 모두 마지막 쪽 다음 인덱스에서 `InvalidArgument`를 반환한다. 쪽 크기 조회는 화면 레이어
//! 트리와 같은 폭·높이를 돌려주며 트리를 새로 만드는 횟수는 0이어야 한다. 픽셀이나 본문 조판의
//! 모양을 판정하는 검사가 아니므로 Native/fresh WASM 실루엣 측정은 비해당이다.

use rhwp_core::diagnostics::perf_counters::{
    reset_thread_page_tree_builds, thread_page_tree_builds,
};
use rhwp_core::native_host::{NativeDocumentSession, NativeHostError};

#[test]
fn screen_metrics_match_painted_pages_without_building_a_tree() {
    let landscape = include_bytes!("../../../samples/hwpx/landscape-001.hwpx");
    let sections =
        include_bytes!("../../../samples/semanticist21-20261124-rework/two-sections-2020.hwpx");
    let documents = [
        NativeDocumentSession::new_blank().unwrap(),
        NativeDocumentSession::open_bytes(landscape, None).unwrap(),
        NativeDocumentSession::open_bytes(sections, None).unwrap(),
    ];
    for session in &documents {
        let count = session.document().page_count();
        assert!(count > 0);
        for index in 0..count {
            reset_thread_page_tree_builds();
            let size = session.page_size(index).unwrap();
            assert_eq!(thread_page_tree_builds(), 0);
            assert!(size.section < size.section_count);

            let screen = session.document().build_page_layer_tree(index).unwrap();
            assert_eq!(
                (size.width, size.height),
                (screen.page_width, screen.page_height)
            );
        }
        assert!(matches!(
            session.page_size(count),
            Err(NativeHostError::InvalidArgument(_))
        ));
    }
    let landscape = documents[1].page_size(0).unwrap();
    assert!(landscape.width > landscape.height);
    let multiple = &documents[2];
    assert_eq!(multiple.page_size(0).unwrap().section_count, 2);
    assert_eq!(
        multiple
            .page_size(multiple.document().page_count() - 1)
            .unwrap()
            .section,
        1
    );
}
