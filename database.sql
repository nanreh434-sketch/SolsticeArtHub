PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS users (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    role TEXT NOT NULL CHECK (role IN ('artist', 'collector')),
    name TEXT NOT NULL,
    email TEXT UNIQUE,
    password_hash TEXT,
    avatar_url TEXT,
    bio TEXT,
    location TEXT,
    is_demo INTEGER NOT NULL DEFAULT 0 CHECK (is_demo IN (0, 1)),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS sessions (
    token_hash TEXT PRIMARY KEY,
    user_id INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS artworks (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    artist_id INTEGER NOT NULL,
    title TEXT NOT NULL,
    category TEXT NOT NULL,
    medium TEXT,
    description TEXT,
    price REAL NOT NULL CHECK (price >= 0),
    image_url TEXT NOT NULL,
    edition_size INTEGER,
    stock INTEGER NOT NULL DEFAULT 1 CHECK (stock >= 0),
    status TEXT NOT NULL DEFAULT 'published' CHECK (status IN ('published', 'draft', 'archived')),
    is_featured INTEGER NOT NULL DEFAULT 0 CHECK (is_featured IN (0, 1)),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (artist_id) REFERENCES users(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS artwork_images (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    artwork_id INTEGER NOT NULL,
    image_url TEXT NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    FOREIGN KEY (artwork_id) REFERENCES artworks(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS saved_artworks (
    collector_id INTEGER NOT NULL,
    artwork_id INTEGER NOT NULL,
    saved_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (collector_id, artwork_id),
    FOREIGN KEY (collector_id) REFERENCES users(id) ON DELETE CASCADE,
    FOREIGN KEY (artwork_id) REFERENCES artworks(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS cart_items (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    collector_id INTEGER NOT NULL,
    artwork_id INTEGER NOT NULL,
    quantity INTEGER NOT NULL DEFAULT 1 CHECK (quantity > 0),
    print_size TEXT NOT NULL DEFAULT 'Original',
    added_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (collector_id, artwork_id, print_size),
    FOREIGN KEY (collector_id) REFERENCES users(id) ON DELETE CASCADE,
    FOREIGN KEY (artwork_id) REFERENCES artworks(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS orders (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    collector_id INTEGER NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'processing', 'shipped', 'delivered', 'cancelled')),
    payment_status TEXT NOT NULL DEFAULT 'awaiting_payment' CHECK (payment_status IN ('awaiting_payment', 'paid', 'refunded')),
    payment_method TEXT NOT NULL DEFAULT 'cash_on_delivery' CHECK (payment_method IN ('cash_on_delivery')),
    subtotal REAL NOT NULL,
    shipping REAL NOT NULL DEFAULT 0,
    total REAL NOT NULL,
    shipping_name TEXT NOT NULL,
    shipping_address TEXT NOT NULL,
    shipping_city TEXT NOT NULL,
    shipping_postal_code TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (collector_id) REFERENCES users(id) ON DELETE RESTRICT
);

CREATE TABLE IF NOT EXISTS order_items (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL,
    artwork_id INTEGER NOT NULL,
    quantity INTEGER NOT NULL CHECK (quantity > 0),
    unit_price REAL NOT NULL,
    print_size TEXT NOT NULL,
    FOREIGN KEY (order_id) REFERENCES orders(id) ON DELETE CASCADE,
    FOREIGN KEY (artwork_id) REFERENCES artworks(id) ON DELETE RESTRICT
);

CREATE TABLE IF NOT EXISTS order_item_commissions (
    order_item_id INTEGER PRIMARY KEY,
    gross_cents INTEGER NOT NULL CHECK (gross_cents >= 0),
    commission_cents INTEGER NOT NULL CHECK (commission_cents >= 0),
    artist_net_cents INTEGER NOT NULL CHECK (artist_net_cents >= 0),
    rate_basis_points INTEGER NOT NULL CHECK (rate_basis_points BETWEEN 1000 AND 2000),
    FOREIGN KEY (order_item_id) REFERENCES order_items(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS payment_transactions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL UNIQUE,
    provider TEXT NOT NULL CHECK (provider IN ('paymongo', 'xendit', 'demo')),
    payment_method TEXT NOT NULL CHECK (payment_method IN ('card', 'gcash', 'xendit')),
    reference_number TEXT NOT NULL UNIQUE,
    checkout_session_id TEXT NOT NULL UNIQUE,
    payment_id TEXT,
    status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'paid', 'expired')),
    is_demo INTEGER NOT NULL DEFAULT 0 CHECK (is_demo IN (0, 1)),
    is_test INTEGER NOT NULL DEFAULT 0 CHECK (is_test IN (0, 1)),
    stock_deducted INTEGER NOT NULL DEFAULT 0 CHECK (stock_deducted IN (0, 1)),
    provider_fee_cents INTEGER NOT NULL DEFAULT 0 CHECK (provider_fee_cents >= 0),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    paid_at TEXT,
    FOREIGN KEY (order_id) REFERENCES orders(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS artist_follows (
    collector_id INTEGER NOT NULL,
    artist_id INTEGER NOT NULL,
    followed_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (collector_id, artist_id),
    FOREIGN KEY (collector_id) REFERENCES users(id) ON DELETE CASCADE,
    FOREIGN KEY (artist_id) REFERENCES users(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS commissions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    artist_id INTEGER NOT NULL,
    collector_id INTEGER NOT NULL,
    title TEXT NOT NULL,
    details TEXT NOT NULL,
    budget REAL NOT NULL CHECK (budget > 0),
    due_date TEXT NOT NULL,
    reference_image TEXT,
    status TEXT NOT NULL DEFAULT 'New' CHECK (status IN ('New', 'Negotiating', 'In progress', 'Done', 'Declined')),
    artist_message TEXT,
    collector_message TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (artist_id) REFERENCES users(id) ON DELETE CASCADE,
    FOREIGN KEY (collector_id) REFERENCES users(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS newsletter_subscribers (
    email TEXT PRIMARY KEY,
    subscribed_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_artworks_artist_status ON artworks (artist_id, status);
CREATE INDEX IF NOT EXISTS idx_orders_collector ON orders (collector_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_commissions_artist_status ON commissions (artist_id, status);

INSERT OR IGNORE INTO users (id, role, name, email, avatar_url, bio, location, is_demo) VALUES
(1, 'artist', 'Lovely Santos', NULL, 'assets/Image 2.jpg', 'Seascape and nature photographer.', 'Cebu, Philippines', 1),
(2, 'artist', 'Leonid', NULL, 'assets/Image 6.jpg', 'Contemporary painter inspired by golden light.', 'Manila, Philippines', 1),
(3, 'artist', 'Tesparg', NULL, 'assets/Image 7.jpg', 'Digital artist and visual storyteller.', 'Baguio, Philippines', 1),
(4, 'artist', 'Ayala Museum Collection', NULL, 'assets/Image 4.jpg', 'A curated collection of Philippine archaeological and cultural works.', 'Makati, Philippines', 1),
(5, 'collector', 'Mia Rivera', NULL, 'assets/Image 1.jpg', 'Independent collector drawn to coastal scenes and contemporary Philippine art.', 'Makati, Philippines', 1),
(6, 'collector', 'Kai Mendoza', NULL, 'assets/Image 3.jpg', 'Collector and supporter of local artists.', 'Quezon City, Philippines', 1),
(7, 'collector', 'Ana Cruz', NULL, 'assets/Image 5.jpg', 'Art lover collecting stories from the islands.', 'Davao, Philippines', 1);

INSERT OR IGNORE INTO artworks (id, artist_id, title, category, medium, description, price, image_url, edition_size, stock, status, is_featured) VALUES
(1, 1, 'Coastal Sunset', 'Photography', 'Archival print', 'A warm seascape capturing the final light of day over calm coastal waters.', 800, 'assets/Image 7.jpg', 50, 8, 'published', 1),
(2, 2, 'Golden Horizon', 'Painting', 'Oil on canvas', 'An expressive study of warm evening light.', 800, 'assets/Image 6.jpg', NULL, 4, 'published', 1),
(3, 3, 'Colorful Soul', 'Digital Art', 'Digital edition', 'A vivid digital portrait about identity and joy.', 800, 'assets/Image 1.jpg', 100, 10, 'published', 1),
(4, 1, 'Sunset Shore', 'Photography', 'Archival print', 'A quiet shoreline as the sun sinks below the horizon.', 1200, 'assets/Image 4.jpg', 30, 4, 'published', 0),
(5, 1, 'Evening Tide', 'Photography', 'Archival print', 'Blue water and a warm sky at the end of day.', 950, 'assets/Image 3.jpg', 25, 0, 'published', 0),
(6, 1, 'Golden Coast', 'Photography', 'Archival print', 'Golden reflections along a peaceful coastline.', 1400, 'assets/Image 5.jpg', 20, 2, 'published', 0);

INSERT OR IGNORE INTO commissions (id, artist_id, collector_id, title, details, budget, due_date, reference_image, status) VALUES
(1, 1, 5, 'Golden hour by the sea', 'A warm coastal landscape with gentle waves and a bright amber sunset. Please keep the composition calm and open.', 1800, '2026-12-18', 'assets/Image 7.jpg', 'New'),
(2, 1, 6, 'Island keepsake', 'A custom print inspired by a quiet island evening. A small boat may be included near the horizon.', 2400, '2026-12-22', 'assets/Image 4.jpg', 'Negotiating'),
(3, 1, 7, 'Personal seascape', 'A commissioned painting based on a family beach photograph.', 3200, '2026-12-28', 'assets/Image 6.jpg', 'In progress');
