# Sourced, not executed. Exports ATLAS_LOCAL_IMAGE for the integration tests: an explicit value wins, otherwise the
# pinned image from dotnet/atlas-local-image.txt (a dated tag or digest, so CI doesn't move under us; R-065).
_atlas_pin_file=${ATLAS_LOCAL_IMAGE_FILE:-"$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/atlas-local-image.txt"}
if [ -n "${ATLAS_LOCAL_IMAGE:-}" ]; then
  export ATLAS_LOCAL_IMAGE
  echo "ATLAS_LOCAL_IMAGE=${ATLAS_LOCAL_IMAGE} (environment)"
  unset _atlas_pin_file
  return 0
fi
if [ ! -f "$_atlas_pin_file" ]; then
  echo "error: Atlas Local pin file not found: $_atlas_pin_file" >&2
  unset _atlas_pin_file
  return 1
fi
_atlas_image=$(head -n 1 "$_atlas_pin_file" | tr -d '\r' | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//')
if [[ ! $_atlas_image =~ :[^:/@]*-[0-9]{8}T[0-9]{6}Z$ && ! $_atlas_image =~ @sha256:[0-9a-f]{64}$ ]]; then
  echo "error: ${_atlas_pin_file} must hold a dated tag (name:tag-YYYYMMDDTHHMMSSZ) or an @sha256 digest, got '${_atlas_image}'" >&2
  unset _atlas_pin_file _atlas_image
  return 1
fi
export ATLAS_LOCAL_IMAGE="$_atlas_image"
echo "ATLAS_LOCAL_IMAGE=${ATLAS_LOCAL_IMAGE} (atlas-local-image.txt)"
unset _atlas_pin_file _atlas_image
