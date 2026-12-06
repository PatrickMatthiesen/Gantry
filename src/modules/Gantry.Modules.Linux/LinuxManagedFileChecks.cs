namespace Gantry.Modules.Linux;

internal static class LinuxManagedFileChecks
{
    // The subshell keeps variables and locale changes local to the function.
    // GNU stat does not follow symlinks by default. A trusted ancestor must be
    // owned by root or the effective user, and must not be group/other writable.
    // Return 0 for a regular file, 44 for missing components, 45 for unsafe
    // paths or other inspection failures. This is a preflight, not a filesystem lock.
    internal const string CheckFunction = """
        check_file() (
            export LC_ALL=C
            case "${1:-}" in
                /*) ;;
                *) return 45 ;;
            esac
            case "$1/" in *//*|*/./*|*/../*) return 45 ;; esac
            uid=$(id -u) || return 45
            remaining=${1#/}
            parent=/
            while :; do
                if kind=$(stat -c '%F' -- "$parent" 2>&1); then
                    [ "$kind" = directory ] || return 45
                    metadata=$(stat -c '%u %a' -- "$parent") || return 45
                    owner=${metadata% *}
                    mode=${metadata#* }
                    { [ "$owner" = 0 ] || [ "$owner" = "$uid" ]; } || return 45
                    case "$mode" in ''|*[!0-7]*) return 45 ;; esac
                    [ "$((0$mode & 022))" -eq 0 ] || return 45
                else
                    case "$kind" in *': No such file or directory') return 44 ;; *) return 45 ;; esac
                fi
                case "$remaining" in
                    */*)
                        parent="${parent%/}/${remaining%%/*}"
                        remaining=${remaining#*/}
                        ;;
                    *) break ;;
                esac
            done
            if kind=$(stat -c '%F' -- "$1" 2>&1); then
                case "$kind" in 'regular file'|'regular empty file') return 0 ;; *) return 45 ;; esac
            else
                case "$kind" in *': No such file or directory') return 44 ;; *) return 45 ;; esac
            fi
        )
        """;
}
