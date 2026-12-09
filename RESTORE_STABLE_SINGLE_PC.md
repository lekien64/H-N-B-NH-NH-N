# Stable single-PC restoration

This branch is based on the verified v0.7.3 single-PC line (`feature/restore-merge`).

Preserved behavior:
- Detect a single patient lookup automatically after the result stabilizes.
- Match an existing appointment by both patient code and receipt/exam-slip code.
- Ignore returned appointments for active duplicate detection.
- Show the duplicate dialog with Return appointment, Change schedule, and Close actions.
- Read the full service instruction from the visible Popover and React-backed source data, preferring the longest valid full description over truncated cell text.

The CefSharp startup diagnostics and runtime-copy build settings are carried over separately. This branch is isolated from `main`, LAN sync, and Supabase branches.

Build output must be tested against the hospital site before merge or distribution.
