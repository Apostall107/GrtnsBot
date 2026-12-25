# Корабль: сайт как point-and-click игра (`/ship`)

- `src/`: исходники. `ship.js` палуба и коридор, `rooms.js` отсеки, `doors.js` двери, `sky.js` космос за окнами, `screens.js` экраны, `game.js` движение, клики и меню профиля, `audio.js` звуки, `cursors.js` курсоры, `data.js` права и сводки из API сайта.
- Сборка после правок (нужен Node.js): `cd ship`, `npm ci`, `npm run build`. Готовые файлы пишутся в `Web/wwwroot/ship` и коммитятся вместе с исходниками: деплой Node.js не требует.
- Права корабль не решает: двери и экраны показывают то, что ответил `/api/me`, а доступ к данным проверяет сервер на каждый запрос.
- Экран открывает `/ship/page?tab=…`: это обычная страница сайта без шапки и меню. Только её разрешено показывать внутри страницы, и только с того же адреса (`WebPanel.cs`).

## Чужое внутри

- Звуки, все CC0, из сборника github.com/Robj1925/free-sfx-library: Ben Burnes («Fans and Drones», «Smol Mechanisms»), NazdyNate («Electromagnetic Sounds»), Kenney, Warfork (Team Forbidden), «100 CC0 SFX», «50 CC0 sci-fi SFX», «30 CC0 sfx loops», «100 CC0 wood metal SFX». Обработка: `tools/make_audio.py`.
- three.js (MIT), текстура metal_plate_02 с Poly Haven (CC0).
