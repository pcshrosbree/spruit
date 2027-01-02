//! The requests to storage, against a server in the test itself.

mod answer_case_tests;
mod answer_tests;
mod arrived_tests;
mod asking;
mod early_token_tests;
mod end_rank_tests;
mod entry_tests;
mod fault_tests;
mod file_part_tests;
mod library_log_tests;
mod list_page_tests;
mod lookup_tests;
mod machine;
mod markers_tests;
pub(crate) mod own_callers;
mod page_bounds_tests;
mod page_case_tests;
mod page_shape_tests;
mod part_case_tests;
mod partition_files_tests;
mod renewal_case_tests;
pub(crate) mod server;
mod setting_tests;
mod shown;
mod silence_tests;
mod thread_tests;
#[expect(
    clippy::wildcard_enum_match_arm,
    reason = "it plays each step of a fetch, and names in each place only what matters there"
)]
mod token_desk_tests;
mod token_end_tests;
mod token_fault_tests;
mod token_goes_out_tests;
mod token_hold_up_tests;
mod token_keeper_tests;
mod token_look_tests;
mod token_mistake_tests;
#[allow(
    dead_code,
    clippy::all,
    clippy::pedantic,
    clippy::restriction,
    reason = "a model that another author wrote, changed only where later records did"
)]
mod token_model;
mod token_place_tests;
mod token_run_tests;
mod token_step_tests;
mod token_table_tests;
mod token_tests;
mod wire_tests;
