package ticket

import "testing"

func TestValidIsTheWholeStringPattern(t *testing.T) {
	good := []string{"tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7", "tk_Zz09Zz09Zz09Zz09Zz09Zz09Zz09Zz09", "tk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}
	bad := []string{
		"", "tk_", "8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7", "TK_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7",
		"tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c", "tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c77",
		"tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7\n", "\ntk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7", " tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7",
		"tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c-", "tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c\x00", "stream-ticket:tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7",
		"tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7\ntk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7",
	}
	for _, s := range good {
		if !Valid(s) {
			t.Errorf("%q should be valid", s)
		}
	}
	for _, s := range bad {
		if Valid(s) {
			t.Errorf("%q should be refused", s)
		}
	}
}

func TestValidUserIsALowerCaseHyphenatedGUID(t *testing.T) {
	for s, want := range map[string]bool{
		"0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d":       true,
		"0A1B2C3D-4E5F-4A6B-8C7D-9E0F1A2B3C4D":       false,
		"0a1b2c3d4e5f4a6b8c7d9e0f1a2b3c4d":           false,
		"0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d\n":     false,
		"":                                           false,
		"{0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d}":     false,
		"0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d-extra": false,
		"0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4g":       false,
		"00000000-0000-0000-0000-000000000000":       true, // a GUID in form; auth never writes it
	} {
		if ValidUser(s) != want {
			t.Errorf("ValidUser(%q) = %v", s, !want)
		}
	}
}

func TestTakeNeverBuildsAKeyFromSomethingThatIsNotATicket(t *testing.T) {
	v := NewValkey("127.0.0.1:1", "") // nothing listens: a call that reached the network would be ErrStore
	defer func() { _ = v.Close() }()
	for _, s := range []string{"", "*", "stream-ticket:x", "tk_short", "tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7\n"} {
		if _, err := v.Take(t.Context(), s); err != ErrNotFound {
			t.Errorf("Take(%q) = %v, want ErrNotFound without a network call", s, err)
		}
	}
}
