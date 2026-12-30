# shellcheck shell=bash
# The database backup's lock: AES-256 with a key that lives apart from the backup.
#
# The dump carries the ASP.NET data-protection keys that open the stored broker
# tokens, so whoever holds the file holds the accounts. The key file is not in the
# checkout, not in .env and never copied to Drive:
#   on the server  ~/.config/openfno/db-backup.key   (or DB_BACKUP_KEY_FILE), mode 600
#   on the Mac     ~/OpenFNO-server-backup/db-backup.key
# A backup cannot be opened without it: a lost server takes its copy along.
#
# Sourced by backup-db-to-drive.sh, check-db-backup.sh, aws/migrate-db.sh and
# aws/restore-check.sh. By hand:
#   openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 \
#     -in algotrading-<stamp>.tar.enc -out algotrading.tar -pass file:<key file>

backup_key_file() { printf '%s' "${DB_BACKUP_KEY_FILE:-$HOME/.config/openfno/db-backup.key}"; }

# Prints what is wrong with the key file, or nothing.
backup_key_problem() {
  local file; file="$(backup_key_file)"
  if [ ! -f "$file" ]; then echo "there is no backup key at $file"; return; fi
  if [ "$(head -1 "$file" | tr -d '[:space:]' | wc -c)" -lt 32 ]; then echo "the backup key at $file is too short"; return; fi
  case "$(ls -ldL "$file")" in
    ????------*) ;;
    *) echo "the backup key at $file can be read by others (chmod 600)" ;;
  esac
}

# stdin to stdout.
backup_encrypt() { nice -n 10 openssl enc -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 -salt -pass "file:$(backup_key_file)"; }
backup_decrypt() { nice -n 10 openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 -pass "file:$(backup_key_file)"; }
backup_sha256() { openssl dgst -sha256 -r | cut -d' ' -f1; }
