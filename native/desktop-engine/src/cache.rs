use std::path::{Path, PathBuf};
/// Only engine-owned media is evictable. Outgoing source files and protocol databases are
/// intentionally outside this traversal, including files reached through symbolic links.
pub fn files(root: &Path) -> Vec<PathBuf> {
    let mut result = vec![];
    if std::fs::symlink_metadata(root).is_ok_and(|m| m.file_type().is_symlink()) {
        return result;
    }
    let Ok(entries) = std::fs::read_dir(root) else {
        return result;
    };
    for e in entries.flatten() {
        let Ok(t) = e.file_type() else { continue };
        if t.is_symlink() {
            continue;
        }
        if t.is_dir() {
            result.extend(files(&e.path()))
        } else if t.is_file() {
            result.push(e.path())
        }
    }
    result
}
pub fn directories(root: &Path, account: &str) -> Vec<PathBuf> {
    let candidates = vec![
        root.join("accounts").join(account).join("media"),
        root.join("temp"),
    ];
    candidates
        .into_iter()
        .filter(|path| {
            let Ok(relative) = path.strip_prefix(root) else {
                return false;
            };
            let mut current = root.to_path_buf();
            for component in relative.components() {
                current.push(component);
                if std::fs::symlink_metadata(&current).is_ok_and(|m| m.file_type().is_symlink()) {
                    return false;
                }
            }
            true
        })
        .collect()
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cache_scope_excludes_credentials_and_originals() {
        let root = std::env::temp_dir().join(format!("telesimple-cache-{}", crate::now()));
        let media = root.join("accounts/a/media");
        std::fs::create_dir_all(&media).unwrap();
        std::fs::write(media.join("image"), b"x").unwrap();
        std::fs::write(root.join("accounts/a/whatsapp.db"), b"session").unwrap();
        std::fs::write(root.join("original.jpg"), b"original").unwrap();
        let listed = directories(&root, "a")
            .iter()
            .flat_map(|d| files(d))
            .collect::<Vec<_>>();
        assert_eq!(listed.len(), 1);
        assert!(listed[0].ends_with("image"));
        std::fs::remove_dir_all(root).unwrap();
    }
}
