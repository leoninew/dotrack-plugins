# syntax=docker/dockerfile:1
# Build context: relays/dotrack-plugin-mirror-relay
# Example:
#   docker buildx build --platform linux/amd64,linux/arm64 \
#     --build-arg VERSION=0.1.0 -f relays/dotrack-plugin-mirror-relay/Dockerfile relays/dotrack-plugin-mirror-relay

FROM --platform=$BUILDPLATFORM golang:1.25-alpine AS builder
WORKDIR /src/dotrack-plugin-mirror-relay

ARG TARGETOS=linux
ARG TARGETARCH=amd64
ARG VERSION=dev
ARG COMMIT=none
ARG BUILD_DATE=unknown

COPY go.mod go.sum ./
RUN go mod download

COPY . ./
RUN CGO_ENABLED=0 GOOS=${TARGETOS} GOARCH=${TARGETARCH} \
    go build -trimpath \
    -ldflags="-s -w -X main.Version=${VERSION} -X main.Commit=${COMMIT} -X main.BuildDate=${BUILD_DATE}" \
    -o /out/dotrack-plugin-mirror-relay ./cmd/dotrack-plugin-mirror-relay

FROM alpine:3.21 AS runtime
RUN apk add --no-cache ca-certificates tzdata \
  && adduser -D -u 10001 -h /var/lib/dotrack-plugin-mirror-relay relay \
  && mkdir -p /var/lib/dotrack-plugin-mirror-relay \
  && chown -R relay:relay /var/lib/dotrack-plugin-mirror-relay

WORKDIR /var/lib/dotrack-plugin-mirror-relay
COPY --from=builder /out/dotrack-plugin-mirror-relay /usr/local/bin/dotrack-plugin-mirror-relay

USER relay
EXPOSE 8443

ENTRYPOINT ["/usr/local/bin/dotrack-plugin-mirror-relay"]
CMD ["serve", "--agents-file", "/var/lib/dotrack-plugin-mirror-relay/agents.json"]
