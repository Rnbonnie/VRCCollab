{ pkgs ? import <nixpkgs> {} }:

pkgs.mkShell {
  buildInputs = with pkgs; [
    go
    git
  ];

  shellHook = ''
    export GOPATH="$PWD/.gopath"
    export GOCACHE="$PWD/.gocache"
    echo "VRCCollab Nix dev shell ready (Go $(go version | awk '{print $3}'))"
  '';
}
