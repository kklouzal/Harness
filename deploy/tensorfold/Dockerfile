# Build on the existing TensorFold 0.6.1 CUDA image; the base includes Torch and
# vision dependencies, including apache-tvm-ffi 0.1.12. Tag the verified local
# image sha256:c701ad0b594e129dfb5b295b2945aaf723c614cc6a9e3bd76b698564e601bef8
# with this name first; BuildKit cannot use a bare image ID in FROM. Override
# the base with a registry digest when publishing.
ARG TENSORFOLD_BASE_IMAGE=harness-tensorfold-base:c701ad0b594e
FROM ${TENSORFOLD_BASE_IMAGE}

# 0.2.8 is the pinned lower version accepted by TensorFold 0.6.1's grammar extra
# (>=0.2.8,<0.3). Build and schema-probe the resulting image before deployment.
ARG XGRAMMAR_VERSION=0.2.8
# The inspected base already satisfies the dependencies. Preserve its Torch,
# transformers, numpy and tvm-ffi versions rather than resolving new versions.
RUN python3 -m pip install --no-cache-dir --no-deps "xgrammar==${XGRAMMAR_VERSION}" \
    && python3 -c "import tensorfold, xgrammar; assert tensorfold.__version__ == '0.6.1'"

COPY scripts/tensorfold_harness.py /opt/harness/tensorfold_harness.py
ENTRYPOINT ["/opt/nvidia/nvidia_entrypoint.sh", "python3", "/opt/harness/tensorfold_harness.py"]
# Supply `serve MODEL` and all current TensorFold flags as container arguments.
