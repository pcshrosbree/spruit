//! Tests of the live messages. Each writes its bytes with [`bytes`], which has nothing of the code under test.

mod amqp_library_tests;
mod amqp_tests;
#[cfg(feature = "storage")]
mod at_a_number_tests;
#[cfg(feature = "storage")]
mod at_a_time_tests;
#[cfg(feature = "storage")]
mod at_an_offset_tests;
pub(super) mod bytes;
mod convert_tests;
mod cursor_tests;
#[cfg(feature = "storage")]
mod epoch_tests;
#[cfg(feature = "storage")]
mod first_checkpoint_tests;
#[cfg(feature = "storage")]
mod first_hub_read_tests;
#[cfg(feature = "storage")]
mod forced_switch_tests;
#[cfg(feature = "storage")]
pub(super) mod frames;
mod hub_fields_tests;
#[cfg(feature = "storage")]
mod hub_names_tests;
#[cfg(feature = "storage")]
pub(crate) mod hub_question_tests;
mod hub_tests;
#[cfg(feature = "storage")]
mod hub_tokens_tests;
#[cfg(feature = "storage")]
mod jump_random_tests;
#[cfg(feature = "storage")]
mod jump_tests;
mod limit_cases;
#[cfg(feature = "storage")]
pub(crate) mod live_case_tests;
#[cfg(feature = "storage")]
mod live_read_tests;
#[cfg(feature = "storage")]
mod lost_place_tests;
#[cfg(feature = "storage")]
pub(crate) mod messages;
#[cfg(feature = "storage")]
mod newest_event_tests;
#[cfg(feature = "storage")]
mod number_start_tests;
#[cfg(feature = "storage")]
mod open_again_random_tests;
#[cfg(feature = "storage")]
mod open_again_tests;
#[cfg(feature = "storage")]
mod question_over_https_tests;
mod reader_tests;
mod sections_tests;
mod sha256;
mod shared_cases;
#[cfg(feature = "storage")]
mod silence_random_tests;
#[cfg(feature = "storage")]
mod silence_tests;
#[cfg(feature = "storage")]
pub(crate) mod speaking_hub;
pub(crate) mod stand_in;
mod steps_tests;
#[cfg(feature = "storage")]
pub(crate) mod strategies;
#[cfg(feature = "storage")]
mod time_start_tests;
#[cfg(feature = "storage")]
mod try_failure_tests;
#[cfg(feature = "storage")]
mod try_tests;
