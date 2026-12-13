.PHONY: test test-integration lint build image

# Pinned so a lint run gives the same answer everywhere. golangci-lint is a GPL-3.0 dev tool, run as a separate program and never
# linked into our code (docs/agent/conventions/go.md).
GOLANGCI_LINT_VERSION ?= v2.15.0

test:
	go test -race -count=1 ./...

# Against a real Valkey (VALKEY_ADDR) and a real Kafka (KAFKA_BROKERS), or throwaway containers started with the Docker CLI when they are not set (Docker must be running).
test-integration:
	go test -tags integration -count=1 -timeout 15m ./internal/ticket/ ./internal/feed/ ./internal/orders/

build:
	go build -o bin/stream-gateway ./cmd/stream-gateway

image:
	docker build -t pp/stream-gateway:dev .

lint:
	@test -z "$$(gofmt -l .)" || { echo "gofmt needed on:"; gofmt -l .; exit 1; }
	go vet ./...
	go vet -tags integration ./...
	go run github.com/golangci/golangci-lint/v2/cmd/golangci-lint@$(GOLANGCI_LINT_VERSION) run
