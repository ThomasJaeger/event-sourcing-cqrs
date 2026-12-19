FROM localstack/localstack:4.14.0

# This release installs its Kinesis backend on the first stream-enabled
# CreateTable. Resolve it once at build time, outside the runtime data volume.
RUN /opt/code/localstack/.venv/bin/python -c "from localstack.packages import InstallTarget; \
    from localstack.services.kinesis.packages import kinesismock_package; \
    kinesismock_package.install(target=InstallTarget.STATIC_LIBS)"
