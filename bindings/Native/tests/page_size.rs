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
