# -*- coding: utf-8 -*-
import os
import sys
import re
import hmac
import time
import random
import logging
import threading
from collections import Counter
from flask import Flask, request, jsonify
import requests
from bs4 import BeautifulSoup
import cv2
import numpy as np
import ddddocr

logging.basicConfig(level=logging.INFO, format="[%(asctime)s] %(message)s")

EDEVLET_URL = "https://www.turkiye.gov.tr/imei-sorgulama"
EDEVLET_SUBMIT_URL = "https://www.turkiye.gov.tr/imei-sorgulama?submit"

REMOFIX_API_TOKEN = os.environ.get("REMOFIX_API_TOKEN", "")
ocr_lock = threading.Lock()

ocr = None
try:
    ocr = ddddocr.DdddOcr(show_ad=False)
    logging.info("Yerel ddddocr ONNX OCR modeli başarıyla yüklendi.")
except Exception as e:
    logging.error(f"OCR yükleme hatası: {e}")

USER_AGENTS = [
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36",
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/127.0.0.0 Safari/537.36",
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36 Edg/126.0.0.0",
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0"
]

def tr_lower(text):
    return (text or "").replace("İ", "i").replace("I", "ı").lower()

def classify_btk_status(durum):
    """
    BTK durum metnini öncelik sırasına göre sınıflandırır.
    Önemli: 'Kopyalanmış/Klon' veya 'Kapatılmış' metinleri içinde 'Kayıtlı' kelimesi geçebileceği için
    olumsuz ve kritik durumlar KAYITLI kontrolünden ÖNCE denetlenir.
    """
    d_lower = tr_lower(durum)
    if any(w in d_lower for w in ["kopyalan", "klon", "eşleşmeyen", "eslesmeyen"]):
        return "KOPYALANMIS"
    if any(w in d_lower for w in ["savcı", "savci", "adli", "çalıntı", "calinti"]):
        return "SAVCILIK_KAPATILMIS"
    if any(w in d_lower for w in ["kullanılmadığı", "kullanilmadigi", "kapatılan", "kapatilan", "1 yıl", "7 yıl", "1 yil", "7 yil"]):
        return "KULLANILMAYAN_KAPATILMIS"
    if any(w in d_lower for w in ["kayıt dışı", "kayit disi", "kayıtsız", "kayitsiz", "bulunamadı", "bulunamadi", "kayıtlı değil", "kayitli degil"]):
        return "KAYIT_DISI"
    if any(w in d_lower for w in ["kayıtlı", "kayitli", "ithalat", "yolcu", "imalat"]):
        return "KAYITLI"
    return "KAYIT_DISI"

def _ocr_classify(img_data):
    with ocr_lock:
        return ocr.classification(img_data).strip()

def solve_captcha_multipass(img_bytes):
    """
    e-Devlet Captcha Çözücü:
    e-Devlet güvenlik kodları daima 5 haneli (küçük/büyük harf ve rakam) olup,
    üzerinde 1px incelikte mavi/pembe parazit çizgiler bulunur.
    OpenCV çoklu filtreleme uygulanarak gürültü çizgileri temizlenir ve çoğunluk oylamasıyla seçilir.
    """
    if not ocr or not img_bytes:
        return ""
    try:
        nparr = np.frombuffer(img_bytes, np.uint8)
        img = cv2.imdecode(nparr, cv2.IMREAD_COLOR)
        if img is None:
            raw_pred = _ocr_classify(img_bytes)
            return "".join(c for c in raw_pred if c.isalnum())

        candidates = []

        # 0. Ham Görsel
        c0 = _ocr_classify(img_bytes)
        if c0:
            candidates.append(c0)

        gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)

        # 1. Kontrast Genişletme + Otsu Eşikleme
        norm = cv2.normalize(gray, None, 0, 255, cv2.NORM_MINMAX)
        _, th1 = cv2.threshold(norm, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        _, b1 = cv2.imencode(".png", th1)
        c1 = _ocr_classify(b1.tobytes())
        if c1:
            candidates.append(c1)

        # 2. Median Blur (3x3) + Otsu (1px ince parazit çizgileri temizler)
        med = cv2.medianBlur(gray, 3)
        _, th2 = cv2.threshold(med, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        _, b2 = cv2.imencode(".png", th2)
        c2 = _ocr_classify(b2.tobytes())
        if c2:
            candidates.append(c2)

        # 3. Morfolojik Açma (Morph Open 2x2) + Otsu
        kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (2, 2))
        morph = cv2.morphologyEx(gray, cv2.MORPH_OPEN, kernel)
        _, th3 = cv2.threshold(morph, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        _, b3 = cv2.imencode(".png", th3)
        c3 = _ocr_classify(b3.tobytes())
        if c3:
            candidates.append(c3)

        # 4. Bilateral Filtreleme + Otsu
        bi = cv2.bilateralFilter(gray, 5, 50, 50)
        _, th4 = cv2.threshold(bi, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        _, b4 = cv2.imencode(".png", th4)
        c4 = _ocr_classify(b4.tobytes())
        if c4:
            candidates.append(c4)

        # 5. Gaussian Blur (3x3) + Otsu
        gauss = cv2.GaussianBlur(gray, (3, 3), 0)
        _, th5 = cv2.threshold(gauss, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        _, b5 = cv2.imencode(".png", th5)
        c5 = _ocr_classify(b5.tobytes())
        if c5:
            candidates.append(c5)

        cleaned_list = []
        for c in candidates:
            cl = "".join(ch for ch in c if ch.isalnum())
            if cl:
                cleaned_list.append(cl)

        len5 = [c for c in cleaned_list if len(c) == 5]
        if len5:
            counts = Counter(len5)
            winner = counts.most_common(1)[0][0]
            logging.info(f"Hibrit OCR (5 Hane Çoğunluk Seçimi): {winner}")
            return winner

        if cleaned_list:
            counts = Counter(cleaned_list)
            winner = counts.most_common(1)[0][0]
            logging.info(f"Hibrit OCR (Yedek Seçim): {winner}")
            return winner

        return ""
    except Exception as ex:
        logging.error(f"Gelişmiş Captcha Çözme Hatası: {ex}")
        return ""

class BTKQueryEngine:
    def __init__(self, max_retries=6):
        self.max_retries = max_retries

    def _make_session(self):
        sess = requests.Session()
        ua = random.choice(USER_AGENTS)
        sess.headers.update({
            "User-Agent": ua,
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8",
            "Accept-Language": "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7",
            "Accept-Encoding": "gzip, deflate, br",
            "Connection": "keep-alive",
            "Sec-Ch-Ua": '"Chromium";v="128", "Not;A=Brand";v="24", "Google Chrome";v="128"',
            "Sec-Ch-Ua-Mobile": "?0",
            "Sec-Ch-Ua-Platform": '"Windows"',
            "Sec-Fetch-Dest": "document",
            "Sec-Fetch-Mode": "navigate",
            "Sec-Fetch-Site": "same-origin",
            "Sec-Fetch-User": "?1",
            "Upgrade-Insecure-Requests": "1"
        })
        return sess

    def _get_and_solve_captcha(self, sess, captcha_src):
        if captcha_src.startswith("/"):
            captcha_src = "https://www.turkiye.gov.tr" + captcha_src

        headers = {"Referer": EDEVLET_URL}
        try:
            r_img = sess.get(captcha_src, headers=headers, timeout=10)
            if r_img.status_code == 200:
                code = solve_captcha_multipass(r_img.content)
                if len(code) == 5:
                    return code
                time.sleep(0.3)
                r_img2 = sess.get(captcha_src, headers=headers, timeout=10)
                if r_img2.status_code == 200:
                    code2 = solve_captcha_multipass(r_img2.content)
                    if len(code2) == 5:
                        return code2
                    if len(code2) > len(code):
                        return code2
                return code
        except Exception as e:
            logging.error(f"Captcha indirme/çözme hatası: {e}")
        return ""

    def _refresh_form_from_soup(self, sess, soup_res):
        new_token_el = soup_res.find("input", {"name": "token"})
        new_captcha_img = soup_res.find("img", {"src": re.compile(r"captcha|guvenlik", re.I)})
        new_captcha_input = soup_res.find("input", {"name": re.compile(r"chkKayitNo|captcha|guvenlik", re.I)})

        new_token = new_token_el.get("value", "") if new_token_el else None
        new_field = new_captcha_input.get("name", "chkKayitNo") if new_captcha_input else None
        new_code = None
        if new_captcha_img:
            time.sleep(1.2)
            new_code = self._get_and_solve_captcha(sess, new_captcha_img.get("src", ""))
        return new_token, new_field, new_code

    def query_imei(self, imei_input):
        clean_imei = re.sub(r"\D", "", str(imei_input))
        if len(clean_imei) != 15:
            return {
                "success": False,
                "category": "HATALI",
                "durum": f"Geçersiz IMEI formatı (15 hane olmalıdır, girilen: {len(clean_imei)})",
                "kaynak": "Doğrulama",
                "sorgu_tarihi": time.strftime("%d.%m.%Y %H:%M:%S"),
                "marka_model": "-"
            }

        logging.info(f"e-Devlet IMEI Canlı Sorgusu Başlatılıyor: {clean_imei}")
        deadline = time.monotonic() + 60.0

        for attempt in range(self.max_retries):
            if time.monotonic() >= deadline:
                break

            try:
                sess = self._make_session()

                r_get = sess.get(EDEVLET_URL, timeout=15)
                if r_get.status_code != 200:
                    logging.warning(f"GET {r_get.status_code} döndü. Tekrar deneniyor ({attempt + 1}/{self.max_retries})...")
                    time.sleep(2)
                    continue

                soup = BeautifulSoup(r_get.text, "html.parser")
                token_el = soup.find("input", {"name": "token"})
                token_val = token_el.get("value", "") if token_el else ""

                captcha_input = soup.find("input", {"name": re.compile(r"chkKayitNo|captcha|guvenlik", re.I)})
                captcha_img = soup.find("img", {"src": re.compile(r"captcha|guvenlik", re.I)})

                captcha_field_name = captcha_input.get("name", "chkKayitNo") if captcha_input else "chkKayitNo"
                captcha_code = ""

                if captcha_img:
                    captcha_code = self._get_and_solve_captcha(sess, captcha_img.get("src", ""))
                    if not captcha_code:
                        logging.warning(f"Captcha ilk aşamada okunamadı. Yeni oturum deneniyor ({attempt + 1}/{self.max_retries})...")
                        time.sleep(1)
                        continue

                in_session_tries = 0
                max_in_session = 3

                while in_session_tries < max_in_session:
                    if time.monotonic() >= deadline:
                        break
                    in_session_tries += 1

                    form_data = {
                        "txtImei": clean_imei,
                        "submit": "Sorgula"
                    }
                    if token_val:
                        form_data["token"] = token_val
                    if captcha_code:
                        form_data[captcha_field_name] = captcha_code

                    post_headers = {
                        "Origin": "https://www.turkiye.gov.tr",
                        "Referer": EDEVLET_URL,
                        "Content-Type": "application/x-www-form-urlencoded"
                    }

                    r_post = sess.post(EDEVLET_SUBMIT_URL, data=form_data, headers=post_headers, timeout=20)
                    if r_post.status_code != 200:
                        time.sleep(1.5)
                        break

                    resp_text = r_post.text
                    resp_lower = tr_lower(resp_text)

                    if any(phrase in resp_lower for phrase in [
                        "teknik aksaklık",
                        "teknik aksaklik",
                        "işleminiz tamamlanamadı",
                        "isleminiz tamamlanamadi"
                    ]):
                        logging.warning(f"e-Devlet 'Teknik Aksaklık' bildirdi! Oturum sıfırlanıyor... ({attempt + 1}/{self.max_retries})")
                        time.sleep(4.0)
                        break

                    soup_res = BeautifulSoup(resp_text, "html.parser")
                    dt_list = soup_res.find_all("dt")
                    dd_list = soup_res.find_all("dd")

                    if dt_list and dd_list:
                        res_dict = {}
                        for dt, dd in zip(dt_list, dd_list):
                            k = dt.get_text(strip=True).rstrip(":")
                            v = dd.get_text(strip=True)
                            res_dict[k] = v

                        durum = res_dict.get("Durum", "")
                        marka_model = res_dict.get("Marka/Model", "-")
                        kaynak = res_dict.get("Kaynak", "e-Devlet / BTK")

                        if durum:
                            cat = classify_btk_status(durum)
                            logging.info(f"Sorgu Başarılı: {clean_imei} -> {durum} [{cat}]")
                            return {
                                "success": True,
                                "imei": clean_imei,
                                "category": cat,
                                "durum": durum,
                                "marka_model": marka_model if marka_model else "-",
                                "kaynak": kaynak,
                                "sorgu_tarihi": time.strftime("%d.%m.%Y %H:%M:%S")
                            }

                    is_captcha_fail = any(phrase in resp_lower for phrase in [
                        "hatalı alanları düzelterek",
                        "hatali alanlari duzelterek",
                        "güvenlik kodunu hatalı",
                        "guvenlik kodunu hatali",
                        "güvenlik kodu",
                        "yeniden deneyiniz"
                    ])

                    if is_captcha_fail:
                        new_token, new_field, new_code = self._refresh_form_from_soup(sess, soup_res)
                        if new_token is not None:
                            token_val = new_token
                        if new_field is not None:
                            captcha_field_name = new_field
                        if new_code:
                            captcha_code = new_code
                            continue
                        break

                    alert_el = soup_res.find("div", class_=re.compile(r"warning|error|info|result", re.I))
                    if alert_el:
                        msg = alert_el.get_text(strip=True)
                        msg_lower = tr_lower(msg)
                        if any(w in msg_lower for w in ["hatalı alan", "yeniden deneyin", "güvenlik kodu"]):
                            new_token, new_field, new_code = self._refresh_form_from_soup(sess, soup_res)
                            if new_token is not None:
                                token_val = new_token
                            if new_field is not None:
                                captcha_field_name = new_field
                            if new_code:
                                captcha_code = new_code
                                continue
                            break

                        # Yalnızca açıkça IMEI kayıt dışı/bulunamadı mesajı ise sonuç say (rastgele bilgilendirme kutularını sayma)
                        if msg and any(w in msg_lower for w in [
                            "kayıt bulunamadı", "kayit bulunamadi",
                            "kayıt dışı", "kayit disi",
                            "bulunamamıştır", "bulunamamistir"
                        ]):
                            logging.info(f"Alert kutusu durumu: {msg}")
                            return {
                                "success": True,
                                "imei": clean_imei,
                                "category": "KAYIT_DISI",
                                "durum": msg,
                                "marka_model": "-",
                                "kaynak": "BTK / e-Devlet",
                                "sorgu_tarihi": time.strftime("%d.%m.%Y %H:%M:%S")
                            }

                    time.sleep(1.2)

                time.sleep(1.5)

            except Exception as e:
                logging.error(f"Sorgu hatası (Deneme {attempt + 1}/{self.max_retries}): {e}")
                time.sleep(2.5)

        return {
            "success": False,
            "imei": clean_imei,
            "category": "HATALI",
            "durum": "Sorgu tamamlanamadı (e-Devlet yanıt vermedi)",
            "marka_model": "-",
            "kaynak": "BTK / e-Devlet",
            "sorgu_tarihi": time.strftime("%d.%m.%Y %H:%M:%S")
        }

engine = BTKQueryEngine()
app = Flask(__name__)

@app.before_request
def require_session_token():
    if REMOFIX_API_TOKEN:
        provided = request.headers.get("X-Remofix-Token", "")
        if not hmac.compare_digest(provided, REMOFIX_API_TOKEN):
            return jsonify({"error": "Unauthorized"}), 401

@app.route("/api/query/single", methods=["GET"])
def api_query_single():
    imei = request.args.get("imei", "")
    res = engine.query_imei(imei)
    return jsonify(res)

@app.route("/api/health", methods=["GET"])
def api_health():
    return jsonify({"status": "ok", "ocr_loaded": ocr is not None})

if __name__ == "__main__":
    port = int(os.environ.get("REMOFIX_ENGINE_PORT", "5892"))
    logging.info(f"RemoFix BTK & Hibrit Captcha Motoru {port} portunda başlatılıyor...")
    app.run(host="127.0.0.1", port=port, debug=False, use_reloader=False, threaded=True)
