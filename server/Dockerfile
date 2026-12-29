# Multi-stage static build for vrccollab-relay
FROM golang:1-alpine AS builder
ENV GOTOOLCHAIN=auto
WORKDIR /src

COPY go.mod go.sum ./
RUN go mod download

COPY . .
RUN CGO_ENABLED=0 GOOS=linux go build -trimpath -ldflags="-s -w" -o /out/vrccollab-relay ./cmd/vrccollab-relay

FROM alpine:3.21
RUN adduser -D -u 10001 vrccollab && mkdir -p /data/blobs && chown -R vrccollab:vrccollab /data
COPY --from=builder /out/vrccollab-relay /usr/local/bin/vrccollab-relay
USER vrccollab

EXPOSE 8765
VOLUME ["/data/blobs"]

ENTRYPOINT ["/usr/local/bin/vrccollab-relay"]
CMD ["-addr", ":8765", "-blob-dir", "/data/blobs", "-max-blob-mb", "128", "-max-room-mb", "2048"]
