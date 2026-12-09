# MRI branch: contrast-agent classification

Base: stable single-PC build branch, with CefSharp startup and full service-reading changes retained.

## MRI wording rules

- `không tiêm chất tương phản` -> `Không tiêm`
- `không có chất tương phản` -> `Không tiêm`
- `có tiêm chất tương phản` -> `Có tiêm`
- `tiêm chất tương phản` -> `Có tiêm`

Negative phrases are checked before positive phrases so "không tiêm chất tương phản" cannot be classified as an injection.

## Compatibility

Existing CT phrases remain supported, including "không tiêm", "không sử dụng thuốc cản quang", "không dùng thuốc cản quang", and "có tiêm thuốc cản quang".

The rules are applied in:
- Patient scan / appointment dialog classification.
- Appointment list counts and filters.
- Database injection-category filtering.

## Manual verification required

Before distributing, test the exact MRI wording used by the hospital website and confirm the saved appointment status and list filter agree.
