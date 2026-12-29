# Foxhole Multiboxer architecture

The WPF shell owns navigation, account state, workflow progress, and window discovery. Account IDs bind workflows, credentials, hotkeys and per-user Steam instances. Discovery associates windows using Windows process token SIDs and requires unique ownership. The native launcher serializes startup and checks the user's Steam instance before forwarding a Foxhole request. Steam shutdown checks the selected SID and executable path.

The manager runs as the signed-in user. Managed Windows user creation, profile deletion and settings copying use an elevated helper with ownership checks. The shared Steam library is linked into each isolated client directory. See [native account findings](NATIVE-ACCOUNT-FINDINGS.md).

WindowLayoutService maps normalized slots to monitor work areas in physical pixels. Automatic placement skips minimized clients. MainWindow.Previews manages embedded and floating DWM thumbnails. Each top-level window owns its registrations and releases them when closed. WPF converts thumbnail surfaces to physical pixels.

ConfigurationStore serializes writes to local application data. Writes use a temporary file and atomic replacement, with a single previous revision. A separate credential vault manages Windows passwords. Diagnostic export filters logs and environment data.
