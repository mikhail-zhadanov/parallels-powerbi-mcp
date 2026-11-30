# Sourced by pbi-desktop-proxy and the install skill. Sets VM from $1; when $1 is
# empty (option left blank) or an unexpanded ${user_config...}, picks the one
# running Parallels VM. Prints the reason to stderr and returns 1 when it cannot.
pick_vm() {
  VM=$1
  case $VM in '${'*) VM= ;; esac
  [ -n "$VM" ] && return 0
  running=$(prlctl list -o name --no-header </dev/null 2>/dev/null | sed 's/[[:space:]]*$//' | grep -v '^$')
  n=$(printf '%s\n' "$running" | grep -c .)
  if [ "$n" -eq 1 ]; then VM=$running; return 0; fi
  if [ "$n" -eq 0 ]; then
    printf 'pbi-desktop: no Parallels VM is running. Start your Windows VM and log on.\n' >&2
  else
    printf 'pbi-desktop: several VMs are running (%s). Set the plugin option "Parallels VM name" in /plugin, or stop the others.\n' "$(printf '%s' "$running" | tr '\n' ',' | sed 's/,/, /g')" >&2
  fi
  return 1
}
