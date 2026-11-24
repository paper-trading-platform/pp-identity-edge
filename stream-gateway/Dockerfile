# syntax=docker/dockerfile:1
#
# stream-gateway as an image (E5.1): a static binary on a small Alpine base, run as a non-root user. No secrets are baked in:
# every setting comes from the environment at run time (see the README). Build it from this folder:
#   docker build -t pp/stream-gateway:dev .

ARG GO_VERSION=1.27

FROM golang:${GO_VERSION} AS build
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY cmd ./cmd
COPY internal ./internal
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /out/stream-gateway ./cmd/stream-gateway

FROM alpine:3.21
# ca-certificates: TLS to Kafka or Valkey later. A fixed uid and gid.
RUN apk add --no-cache ca-certificates && addgroup -g 10001 -S app \
 && adduser -u 10001 -S -G app -H -s /sbin/nologin app
COPY --from=build /out/stream-gateway /usr/local/bin/stream-gateway
USER 10001:10001

ENV STREAM_ADDR=:8090
EXPOSE 8090

# The binary asks its own /healthz (the exit code is the answer): the process is up, whatever its dependencies do.
HEALTHCHECK --interval=10s --timeout=5s --start-period=10s --retries=3 \
  CMD ["stream-gateway", "healthcheck"]

ENTRYPOINT ["stream-gateway"]
