# The renewal run for a real hub: built without the test harness, in an image with the system's root
# certificates and nothing else. Build it from a clean checkout of COMMIT, with this folder as the
# context.
FROM rust:1.100.1-slim-bookworm@sha256:47145dcd375f5f2a29b245a79009b5a341c6001cf42e9bff5f5e5ab9f4abf16a AS build
WORKDIR /src
COPY Cargo.toml Cargo.lock ./
COPY src src
RUN cargo build --release --locked

FROM gcr.io/distroless/cc-debian12:nonroot@sha256:9dac0a79194e45a7da0158a9c6da57b217585af0786db3845d1f0ec1a0dd182f
ARG COMMIT
LABEL org.opencontainers.image.revision=$COMMIT
COPY --from=build /src/target/release/spike-renew /spike-renew
# The mounted certificate, as in the producer's image.
ENV SPRUIT_CERT=/in/secret
USER 65534:65534
ENTRYPOINT ["/spike-renew"]
