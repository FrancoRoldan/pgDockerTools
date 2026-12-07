#!/usr/bin/env sh
# Builds pgdocker and installs it for the current user (no sudo needed).
# Usage, from the repo root:  sh scripts/install.sh
# Run it again to update: the binary is replaced, your pgdocker.yml is kept.
set -eu

install_dir="$HOME/.local/share/pgdocker"
bin_dir="$HOME/.local/bin"
repo="$(cd "$(dirname "$0")/.." && pwd)"

command -v dotnet >/dev/null 2>&1 || {
    echo ".NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download" >&2
    exit 1
}

echo "Building pgdocker..."
dotnet publish "$repo/src/PgDocker.Cli" -c Release -r linux-x64 -o "$install_dir" --nologo -v q

config="$install_dir/pgdocker.yml"
if [ ! -f "$config" ]; then
    # Absolute backup path, so backups land in one place whatever folder you run pgdocker from.
    sed "s|path: ./backups|path: $install_dir/backups|" "$repo/pgdocker.template.yml" > "$config"
    chmod 600 "$config"
    echo "Created config: $config"
else
    echo "Kept existing config: $config"
fi

# Wrapper instead of a symlink, so pgdocker finds pgdocker.yml next to the real binary.
mkdir -p "$bin_dir"
printf '#!/usr/bin/env sh\nexec "%s/pgdocker" "$@"\n' "$install_dir" > "$bin_dir/pgdocker"
chmod +x "$bin_dir/pgdocker" "$install_dir/pgdocker"

path_line='export PATH="$HOME/.local/bin:$PATH"'
case ":$PATH:" in
    *":$bin_dir:"*) ;;
    *) if ! grep -qxF "$path_line" "$HOME/.profile" 2>/dev/null; then
           echo "$path_line" >> "$HOME/.profile"
       fi
       echo "~/.local/bin is in PATH via ~/.profile (open a new terminal)" ;;
esac

echo
echo "pgdocker installed. Next: edit $config, then run 'pgdocker backup'."
