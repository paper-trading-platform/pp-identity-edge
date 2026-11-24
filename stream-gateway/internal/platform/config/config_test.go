package config

import (
	"strings"
	"testing"
)

func env(m map[string]string) func(string) string { return func(k string) string { return m[k] } }

func TestLoadReadsTheSettingsAndDefaultsTheAddress(t *testing.T) {
	c, err := Load(env(map[string]string{"VALKEY_ADDR": "valkey:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088"}))
	if err != nil {
		t.Fatal(err)
	}
	if c.Addr != ":8090" || c.ValkeyAddr != "valkey:6379" || c.AllowedOrigin != "http://localhost:8088" {
		t.Fatalf("%+v", c)
	}
}

func TestLoadRefusesWhatIsMissingOrBadAndNamesOnlyTheVariable(t *testing.T) {
	cases := []struct {
		name string
		env  map[string]string
		want string
	}{
		{"no valkey", map[string]string{"STREAM_ALLOWED_ORIGIN": "http://localhost:8088"}, "VALKEY_ADDR"},
		{"no origin", map[string]string{"VALKEY_ADDR": "v:6379"}, "STREAM_ALLOWED_ORIGIN"},
		{"a wildcard", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "*"}, "STREAM_ALLOWED_ORIGIN"},
		{"a path", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088/app"}, "STREAM_ALLOWED_ORIGIN"},
		{"a trailing slash", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088/"}, "STREAM_ALLOWED_ORIGIN"},
		{"a list", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://a.test,http://b.test"}, "STREAM_ALLOWED_ORIGIN"},
		{"another scheme", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "ftp://localhost"}, "STREAM_ALLOWED_ORIGIN"},
		{"user info", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://user:secretpass@localhost"}, "STREAM_ALLOWED_ORIGIN"},
		{"an upper case host", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://LOCALHOST:8088"}, "STREAM_ALLOWED_ORIGIN"},
		{"the default http port", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:80"}, "STREAM_ALLOWED_ORIGIN"},
		{"the default https port", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "https://example.test:443"}, "STREAM_ALLOWED_ORIGIN"},
		{"a wildcard host", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://*.example.test"}, "STREAM_ALLOWED_ORIGIN"},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			_, err := Load(env(c.env))
			if err == nil || !strings.Contains(err.Error(), c.want) {
				t.Fatalf("Load = %v, want an error naming %s", err, c.want)
			}
			for _, v := range c.env {
				if strings.Contains(v, "secretpass") && strings.Contains(err.Error(), "secretpass") {
					t.Fatalf("the error quotes a value: %v", err)
				}
			}
		})
	}
}
