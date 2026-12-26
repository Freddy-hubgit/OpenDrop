# Quick Share: locally learned device names

Some Android devices advertise an endpoint without a public device name. A file sender can nevertheless supply a name in its connection request. After a user-approved inbound file has been completely received and saved, the helper remembers the display label in RAM. It is only applied to a unique discovery entry matching both the four-character endpoint ID and the IPv4 source address. Public names always take precedence.

The label expires after ten minutes (UI refresh within ten seconds of expiry), is bounded to 128 entries, and is cleared by restarting the helper, disabling visibility, or changing the active network. No persistent cross-network tracking, identity verification, automatic acceptance or contact permissions are added. PIN confirmation still applies to every transfer. If Android uses different IDs when sending and advertising, no label will be assigned automatically; a manual alias is a separate potential feature. The displayed label is marked as unverified. Unknown devices remain sendable.

Run the isolated tests with `python tests/test_quickshare_peer_names.py`.
