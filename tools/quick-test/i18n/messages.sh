print_message() {
    local language="${LC_ALL:-${LC_MESSAGES:-${LANG:-zh}}}" message
    case "$language" in
        zh*) language=zh ;;
        *) language=default ;;
    esac
    message="$(/usr/bin/plutil -extract "$1" raw -o - -- "$messages_dir/$language.json")"
    printf '%s\n' "${message//\{\{Value\}\}/${2-}}"
}
